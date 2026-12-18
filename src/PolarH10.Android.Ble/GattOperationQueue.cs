namespace PolarH10.Android.Ble;

/// <summary>
/// Strictly serialized asynchronous queue for Android BluetoothGatt operations.
/// Android silently drops concurrent GATT reads, writes, descriptor writes, and MTU requests;
/// every operation must complete (or time out) before the next starts.
/// </summary>
public sealed class GattOperationQueue : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _pendingSync = new();
    private Action<Exception>? _failActiveOp;
    private bool _disposed;

    public async Task<T> EnqueueAsync<T>(
        string operationName,
        Func<TaskCompletionSource<T>, bool> initiate,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_pendingSync)
            {
                _failActiveOp = ex => tcs.TrySetException(ex);
            }

            try
            {
                bool started;
                try
                {
                    started = initiate(tcs);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"GATT operation '{operationName}' threw synchronously.", ex);
                }

                if (!started)
                    throw new InvalidOperationException($"Android BluetoothGatt rejected operation '{operationName}' (returned false).");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeout);

                using var reg = timeoutCts.Token.Register(() =>
                {
                    if (cancellationToken.IsCancellationRequested)
                        tcs.TrySetCanceled(cancellationToken);
                    else
                        tcs.TrySetException(new TimeoutException($"GATT operation '{operationName}' timed out after {timeout.TotalSeconds:F1}s."));
                });

                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_pendingSync)
                {
                    _failActiveOp = null;
                }
            }
        }
        finally
        {
            if (!_disposed)
                _gate.Release();
        }
    }

    /// <summary>
    /// Immediately fails any in-flight GATT operation (e.g. when BLE disconnects unexpectedly).
    /// </summary>
    public void FailAllPending(Exception exception)
    {
        Action<Exception>? fail;
        lock (_pendingSync)
        {
            fail = _failActiveOp;
        }

        fail?.Invoke(exception);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        FailAllPending(new ObjectDisposedException(nameof(GattOperationQueue)));
        _gate.Dispose();
    }
}

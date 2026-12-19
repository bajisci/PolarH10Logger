using Android.Content;
using PolarH10.Protocol;
using PolarH10.Protocol.Models;

namespace PolarH10.Android.Ble;

/// <summary>
/// Manages an entire overnight Polar H10 recording session:
/// - Infinite bounded-backoff auto-reconnect (2s, 4s, 8s, 15s, 30s max)
/// - Anti-zombie no-data watchdog (15s startup / 20s mid-session)
/// - Automatic GATT cache refresh and segment rotation on reconnect gaps
/// - Periodic file flushes (every 5s), RSSI reads (every 5s), and Battery reads (every 30m)
/// - Real-time TelemetrySnapshot updates for UI and ForegroundService notification
/// </summary>
public sealed class PolarConnectionManager : IDisposable
{
    private static readonly TimeSpan SupervisorInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RssiPollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromMinutes(30);

    private readonly Context _context;
    private readonly ISessionOutputStore? _customStoreOverride;
    private ISessionOutputStore _store;
    private DiagnosticLogWriter _log;
    private readonly ReconnectPolicy _reconnectPolicy = new();
    private readonly WatchdogTracker _watchdog = new();
    private readonly HrvCalculator _hrv = new();
    private readonly object _stateSync = new();
    private readonly Queue<(DateTime Utc, int Count)> _accRateWindow = new();

    private CancellationTokenSource? _sessionCts;
    private Task? _sessionTask;
    private PolarSessionWriter? _writer;
    private PolarBleClient? _activeClient;
    private TaskCompletionSource<string>? _connectionBrokenTcs;

    private RecordingConfig? _config;
    private PolarConnectionState _connectionState = PolarConnectionState.Idle;
    private string _statusMessage = "Idle";
    private int? _heartRateBpm;
    private int? _lastRrMs;
    private int? _lastAccX;
    private int? _lastAccY;
    private int? _lastAccZ;
    private int _configuredAccHz = 25;
    private int? _batteryPercent;
    private int? _rssiDbm;
    private DateTime? _startedAtUtc;
    private long _rrSampleCount;
    private long _accSampleCount;
    private int _reconnectCount;
    private int _watchdogTriggerCount;
    private bool _hasEverConnected;
    private bool _disposed;

    public PolarConnectionManager(Context context, ISessionOutputStore? outputStore = null)
    {
        _context = context.ApplicationContext ?? context;
        _customStoreOverride = outputStore;
        _store = outputStore ?? new AndroidDocumentsOutputStore(_context);
        _log = CreateLogWriter(_store);
    }

    private DiagnosticLogWriter CreateLogWriter(ISessionOutputStore store)
    {
        var log = new DiagnosticLogWriter(store);
        log.EntryLogged += entry => DiagnosticEntryLogged?.Invoke(entry);
        return log;
    }

    public event Action<TelemetrySnapshot>? TelemetryUpdated;
    public event Action<string>? DiagnosticEntryLogged;

    public TelemetrySnapshot GetSnapshot()
    {
        lock (_stateSync)
        {
            return BuildSnapshotLocked(DateTime.UtcNow);
        }
    }

    public void Start(RecordingConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateSync)
        {
            if (_sessionTask is not null && !_sessionTask.IsCompleted)
                return;

            _config = config;
            _connectionState = PolarConnectionState.Connecting;
            _statusMessage = $"Connecting to {config.DeviceName}...";
            _heartRateBpm = null;
            _lastRrMs = null;
            _lastAccX = null;
            _lastAccY = null;
            _lastAccZ = null;
            _configuredAccHz = config.AccSampleRateHz;
            _batteryPercent = null;
            _rssiDbm = null;
            _startedAtUtc = DateTime.UtcNow;
            _rrSampleCount = 0;
            _accSampleCount = 0;
            _reconnectCount = 0;
            _watchdogTriggerCount = 0;
            _hasEverConnected = false;
            _accRateWindow.Clear();

            _reconnectPolicy.Reset();
            _watchdog.Reset();
            _hrv.Reset();

            _store = _customStoreOverride ?? new AndroidDocumentsOutputStore(_context, config.OutputTreeUri);
            _log = CreateLogWriter(_store);

            _writer = new PolarSessionWriter(_store, config);
            _sessionCts = new CancellationTokenSource();
            var ct = _sessionCts.Token;

            _log.Log("SESSION", $"Starting recording for {config.DeviceName} ({config.DeviceAddress}, ID={config.DeviceId}) [RR={config.LogRr}, ACC={config.LogAcc}@{config.AccSampleRateHz}Hz, HR={config.LogHr}]");
            _sessionTask = Task.Run(() => RunSessionLoopAsync(config, ct), CancellationToken.None);
        }

        EmitTelemetry();
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? sessionTask;

        lock (_stateSync)
        {
            cts = _sessionCts;
            sessionTask = _sessionTask;
            if (cts is null || sessionTask is null)
                return;

            _connectionState = PolarConnectionState.Stopping;
            _statusMessage = "Stopping safely...";
        }

        EmitTelemetry();
        _log.Log("SESSION", "User requested Stop Recording.");

        try { cts.Cancel(); } catch { }

        if (sessionTask is not null)
        {
            try { await sessionTask.ConfigureAwait(false); } catch { }
        }

        lock (_stateSync)
        {
            _sessionCts?.Dispose();
            _sessionCts = null;
            _sessionTask = null;
            _connectionState = PolarConnectionState.Idle;
            _statusMessage = "Idle";
            _heartRateBpm = null;
            _lastRrMs = null;
            _lastAccX = null;
            _lastAccY = null;
            _lastAccZ = null;
            _batteryPercent = null;
            _rssiDbm = null;
            _startedAtUtc = null;
            _rrSampleCount = 0;
            _accSampleCount = 0;
            _reconnectCount = 0;
            _watchdogTriggerCount = 0;
            _accRateWindow.Clear();
            _watchdog.Reset();
            _hrv.Reset();
        }

        EmitTelemetry();
    }

    private async Task RunSessionLoopAsync(RecordingConfig config, CancellationToken ct)
    {
        var attemptNumber = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                attemptNumber++;
                var isReconnect = _hasEverConnected || attemptNumber > 1;

                if (isReconnect)
                {
                    lock (_stateSync)
                    {
                        _connectionState = PolarConnectionState.Reconnecting;
                        _statusMessage = $"Reconnecting (attempt #{attemptNumber})...";
                    }
                    EmitTelemetry();
                }
                else
                {
                    lock (_stateSync)
                    {
                        _connectionState = PolarConnectionState.Connecting;
                        _statusMessage = $"Connecting to {config.DeviceName}...";
                    }
                    EmitTelemetry();
                }

                var client = new PolarBleClient(_context, _log);
                var brokenTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                lock (_stateSync)
                {
                    _activeClient = client;
                    _connectionBrokenTcs = brokenTcs;
                }

                AttachClientEvents(client, config, brokenTcs);

                try
                {
                    lock (_stateSync)
                    {
                        _connectionState = PolarConnectionState.Configuring;
                        _statusMessage = isReconnect
                            ? $"Reconfiguring streams (attempt #{attemptNumber})..."
                            : "Configuring BLE & PMD streams...";
                    }
                    EmitTelemetry();

                    var negotiatedAcc = await client.ConnectAndStartAsync(config, ct).ConfigureAwait(false);

                    lock (_stateSync)
                    {
                        if (_hasEverConnected)
                            _reconnectCount++;
                        _hasEverConnected = true;

                        if (negotiatedAcc is not null)
                            _configuredAccHz = negotiatedAcc.SampleRateHz;

                        _connectionState = PolarConnectionState.Recording;
                        _statusMessage = "Recording";
                        _watchdog.OnStreamStarted(DateTime.UtcNow);
                    }

                    EmitTelemetry();
                    _log.Log("SESSION", $"Streaming active (attempt #{attemptNumber}, reconnects={_reconnectCount}).");

                    // Stay in supervisor loop until user cancels OR BLE disconnects OR watchdog triggers
                    var disconnectReason = await SuperviseActiveConnectionAsync(client, config, brokenTcs, ct).ConfigureAwait(false);

                    if (ct.IsCancellationRequested)
                    {
                        // User stopped recording: send Stop ACC cleanly before disconnecting!
                        await client.GracefulStopAndCloseAsync(stopPmdAcc: config.LogAcc, refreshGattCache: false).ConfigureAwait(false);
                        break;
                    }

                    // Unexpected disconnect or watchdog trip:
                    // Close dead GATT + refresh cache + rotate output segment files!
                    _log.Log("RECOVERY", $"Connection interrupted ({disconnectReason}). Rotating segment & refreshing GATT cache...");
                    _writer?.Flush();
                    _writer?.RequestSegmentRotation();
                    client.CloseGatt(refreshGattCache: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await client.GracefulStopAndCloseAsync(stopPmdAcc: config.LogAcc, refreshGattCache: false).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    _log.Log("BLE", $"Connect/configure attempt #{attemptNumber} failed: {ex.Message}");
                    client.CloseGatt(refreshGattCache: true);
                }
                finally
                {
                    lock (_stateSync)
                    {
                        if (ReferenceEquals(_activeClient, client))
                            _activeClient = null;
                        if (ReferenceEquals(_connectionBrokenTcs, brokenTcs))
                            _connectionBrokenTcs = null;
                    }

                    client.Dispose();
                }

                if (ct.IsCancellationRequested)
                    break;

                var delay = _reconnectPolicy.NextDelay();
                _log.Log("RECONNECT", $"Waiting {delay.TotalSeconds:F0}s before reconnect attempt #{attemptNumber + 1}...");

                lock (_stateSync)
                {
                    _connectionState = PolarConnectionState.Reconnecting;
                    _statusMessage = $"Reconnecting in {delay.TotalSeconds:F0}s (attempt #{attemptNumber + 1})...";
                }
                EmitTelemetry();

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch (Exception ex)
            {
                _log.Log("WRITER", $"Error finalizing session files: {ex.Message}");
            }

            lock (_stateSync)
            {
                _writer = null;
            }

            _log.Log("SESSION", "Session stopped cleanly. All files flushed and closed.");
        }
    }

    private void AttachClientEvents(PolarBleClient client, RecordingConfig config, TaskCompletionSource<string> brokenTcs)
    {
        client.HrMeasurementReceived += (packet, utcNow) =>
        {
            try
            {
                _writer?.WriteHrMeasurement(packet);
            }
            catch (Exception ex)
            {
                _log.Log("WRITER", $"Error writing HR/RR packet: {ex.Message}");
            }

            lock (_stateSync)
            {
                _watchdog.RecordHrPacket(utcNow);
                _heartRateBpm = packet.HeartRate.HeartRateBpm;
                if (packet.RrSamples.Count > 0)
                {
                    foreach (var rr in packet.RrSamples)
                        _hrv.AddBeat(rr.PhoneTimestampLocal.ToUniversalTime(), rr.ExactIntervalMs);
                    _lastRrMs = packet.RrSamples[^1].IntervalMs;
                    _rrSampleCount += packet.RrSamples.Count;
                }

                // Reset backoff once real packets are flowing
                if (IsStreamingHealthyLocked(config))
                    _reconnectPolicy.Reset();
            }
        };

        client.AccDataReceived += (packet, utcNow) =>
        {
            try
            {
                _writer?.WriteAccSamples(packet.Samples);
            }
            catch (Exception ex)
            {
                _log.Log("WRITER", $"Error writing ACC packet: {ex.Message}");
            }

            lock (_stateSync)
            {
                _watchdog.RecordAccPacket(utcNow);
                if (packet.Samples.Count > 0)
                {
                    var last = packet.Samples[^1];
                    _lastAccX = last.X;
                    _lastAccY = last.Y;
                    _lastAccZ = last.Z;
                    _accSampleCount += packet.Samples.Count;
                    _accRateWindow.Enqueue((utcNow, packet.Samples.Count));
                }

                if (IsStreamingHealthyLocked(config))
                    _reconnectPolicy.Reset();
            }
        };

        client.BatteryLevelReceived += pct =>
        {
            lock (_stateSync) _batteryPercent = pct;
        };

        client.RssiReceived += rssi =>
        {
            lock (_stateSync) _rssiDbm = rssi;
        };

        client.Disconnected += gattStatus =>
        {
            brokenTcs.TrySetResult($"GATT disconnected (status={gattStatus})");
        };

        client.StatusChanged += statusMsg =>
        {
            lock (_stateSync)
            {
                _statusMessage = statusMsg;
            }
            EmitTelemetry();
        };
    }

    private async Task<string> SuperviseActiveConnectionAsync(
        PolarBleClient client,
        RecordingConfig config,
        TaskCompletionSource<string> brokenTcs,
        CancellationToken ct)
    {
        var lastFlushUtc = DateTime.UtcNow;
        var lastRssiUtc = DateTime.MinValue;
        var lastBatteryUtc = DateTime.UtcNow; // Already read on connect
        var flushInterval = TimeSpan.FromSeconds(Math.Max(1, config.FlushIntervalSeconds));

        while (!ct.IsCancellationRequested && !brokenTcs.Task.IsCompleted)
        {
            var delayTask = Task.Delay(SupervisorInterval, ct);
            var completed = await Task.WhenAny(brokenTcs.Task, delayTask).ConfigureAwait(false);
            if (completed == brokenTcs.Task)
                return await brokenTcs.Task.ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return "User stopped";

            var now = DateTime.UtcNow;

            // 1. Evaluate Anti-Zombie No-Data Watchdog
            string? stallReason;
            lock (_stateSync)
            {
                stallReason = _watchdog.EvaluateStallReason(now, config.RequiresHrCharacteristic, config.LogAcc);
                if (stallReason is not null)
                    _watchdogTriggerCount++;
            }

            if (stallReason is not null)
            {
                _log.Log("WATCHDOG", $"TRIGGERED (#{_watchdogTriggerCount}): {stallReason}");
                brokenTcs.TrySetResult($"Watchdog: {stallReason}");
                return $"Watchdog: {stallReason}";
            }

            // 2. Periodic Flush (every 5s)
            if ((now - lastFlushUtc) >= flushInterval)
            {
                try { _writer?.Flush(); }
                catch (Exception ex) { _log.Log("WRITER", $"Periodic flush error: {ex.Message}"); }
                lastFlushUtc = now;
            }

            // 3. Periodic RSSI Read (every 5s)
            if ((now - lastRssiUtc) >= RssiPollInterval && client.IsConnected)
            {
                lastRssiUtc = now;
                _ = client.ReadRemoteRssiAsync(ct);
            }

            // 4. Periodic Battery Read (every 30 min)
            if ((now - lastBatteryUtc) >= BatteryPollInterval && client.IsConnected)
            {
                lastBatteryUtc = now;
                _ = client.ReadBatteryLevelAsync(ct);
            }

            // 5. Push live telemetry snapshot (1 Hz)
            EmitTelemetry();
        }

        return brokenTcs.Task.IsCompleted ? await brokenTcs.Task.ConfigureAwait(false) : "User stopped";
    }

    private bool IsStreamingHealthyLocked(RecordingConfig config)
    {
        var hrOk = !config.RequiresHrCharacteristic || _watchdog.LastHrPacketUtc.HasValue;
        var accOk = !config.LogAcc || _watchdog.LastAccPacketUtc.HasValue;
        return hrOk && accOk;
    }

    private double ComputeAccRateHzLocked(DateTime utcNow)
    {
        var cutoff = utcNow.AddSeconds(-2.0);
        while (_accRateWindow.Count > 0 && _accRateWindow.Peek().Utc < cutoff)
            _accRateWindow.Dequeue();

        if (_accRateWindow.Count == 0)
            return 0.0;

        var total = 0;
        foreach (var entry in _accRateWindow)
            total += entry.Count;

        return total / 2.0;
    }

    private TelemetrySnapshot BuildSnapshotLocked(DateTime utcNow)
    {
        var expectHr = _config?.RequiresHrCharacteristic ?? false;
        var expectAcc = _config?.LogAcc ?? false;
        var health = _watchdog.EvaluateHealth(_connectionState, utcNow, expectHr, expectAcc);
        var segInfo = _writer?.GetActiveSegmentInfo() ?? ActiveSegmentInfo.Empty;

        return new TelemetrySnapshot(
            _connectionState,
            _statusMessage,
            _config?.DeviceName,
            _config?.DeviceId,
            _config?.DeviceAddress,
            _heartRateBpm,
            _lastRrMs,
            _hrv.ComputeRmssdMs(utcNow),
            _lastAccX,
            _lastAccY,
            _lastAccZ,
            ComputeAccRateHzLocked(utcNow),
            _configuredAccHz,
            _batteryPercent,
            _rssiDbm,
            _startedAtUtc,
            _watchdog.LastHrPacketUtc,
            _watchdog.LastAccPacketUtc,
            _rrSampleCount,
            _accSampleCount,
            _reconnectCount,
            _watchdogTriggerCount,
            segInfo,
            health);
    }

    private void EmitTelemetry()
    {
        TelemetrySnapshot snapshot;
        lock (_stateSync)
        {
            snapshot = BuildSnapshotLocked(DateTime.UtcNow);
        }

        TelemetryUpdated?.Invoke(snapshot);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try { _sessionCts?.Cancel(); } catch { }
        try { _activeClient?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        _sessionCts?.Dispose();
    }
}

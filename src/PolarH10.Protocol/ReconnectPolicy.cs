namespace PolarH10.Protocol;

/// <summary>
/// Bounded exponential backoff reconnect policy (2s, 4s, 8s, 15s, 30s max)
/// that repeats indefinitely until explicitly stopped by the user.
/// </summary>
public sealed class ReconnectPolicy
{
    private static readonly TimeSpan[] DefaultSchedule =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
    ];

    private readonly TimeSpan[] _schedule;
    private int _consecutiveFailures;

    public ReconnectPolicy(TimeSpan[]? schedule = null)
    {
        _schedule = schedule is { Length: > 0 } ? schedule : DefaultSchedule;
    }

    public int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>
    /// Advances the failure counter and returns the next backoff delay.
    /// </summary>
    public TimeSpan NextDelay()
    {
        var idx = Math.Min(_consecutiveFailures, _schedule.Length - 1);
        _consecutiveFailures++;
        return _schedule[idx];
    }

    /// <summary>
    /// Resets the backoff counter once a connection is healthy and streaming data.
    /// </summary>
    public void Reset()
    {
        _consecutiveFailures = 0;
    }
}

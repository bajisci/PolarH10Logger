using PolarH10.Protocol.Models;

namespace PolarH10.Protocol;

/// <summary>
/// Anti-zombie no-data watchdog and live data health tracker.
/// Detects "connected-but-zero-data" hangs after startup (> 15s) or mid-session (> 20s)
/// on any enabled BLE stream (HR/RR and/or PMD ACC).
/// </summary>
public sealed class WatchdogTracker
{
    public TimeSpan InitialNoDataTimeout { get; }
    public TimeSpan MidSessionSilenceTimeout { get; }
    public TimeSpan HealthyHeartbeatWindow { get; }

    private DateTime? _streamingStartedUtc;
    private DateTime? _lastHrPacketUtc;
    private DateTime? _lastAccPacketUtc;

    public WatchdogTracker(
        TimeSpan? initialNoDataTimeout = null,
        TimeSpan? midSessionSilenceTimeout = null,
        TimeSpan? healthyHeartbeatWindow = null)
    {
        InitialNoDataTimeout = initialNoDataTimeout ?? TimeSpan.FromSeconds(15);
        MidSessionSilenceTimeout = midSessionSilenceTimeout ?? TimeSpan.FromSeconds(20);
        HealthyHeartbeatWindow = healthyHeartbeatWindow ?? TimeSpan.FromSeconds(3);
    }

    public DateTime? LastHrPacketUtc => _lastHrPacketUtc;
    public DateTime? LastAccPacketUtc => _lastAccPacketUtc;

    public void OnStreamStarted(DateTime utcNow)
    {
        _streamingStartedUtc = utcNow;
        _lastHrPacketUtc = null;
        _lastAccPacketUtc = null;
    }

    public void Reset()
    {
        _streamingStartedUtc = null;
        _lastHrPacketUtc = null;
        _lastAccPacketUtc = null;
    }

    public void RecordHrPacket(DateTime utcNow) => _lastHrPacketUtc = utcNow;

    public void RecordAccPacket(DateTime utcNow) => _lastAccPacketUtc = utcNow;

    /// <summary>
    /// Checks whether any enabled stream has stalled past the startup or mid-session timeout.
    /// Returns a diagnostic reason string when tripped, or null if healthy.
    /// </summary>
    public string? EvaluateStallReason(DateTime utcNow, bool expectHr, bool expectAcc)
    {
        if (!_streamingStartedUtc.HasValue)
            return null;

        if (expectHr)
        {
            var reason = CheckStream("HR/RR", _lastHrPacketUtc, _streamingStartedUtc.Value, utcNow);
            if (reason is not null)
                return reason;
        }

        if (expectAcc)
        {
            var reason = CheckStream("ACC", _lastAccPacketUtc, _streamingStartedUtc.Value, utcNow);
            if (reason is not null)
                return reason;
        }

        return null;
    }

    /// <summary>
    /// Evaluates the live UI heartbeat indicator (Green = packets arrived within 3s on all enabled streams).
    /// </summary>
    public DataHealthStatus EvaluateHealth(PolarConnectionState state, DateTime utcNow, bool expectHr, bool expectAcc)
    {
        if (state == PolarConnectionState.Idle)
            return DataHealthStatus.Idle;

        if (state is PolarConnectionState.Reconnecting or PolarConnectionState.Error)
            return DataHealthStatus.Disconnected;

        if (state != PolarConnectionState.Recording)
            return DataHealthStatus.Stalled;

        var hrFresh = !expectHr || (_lastHrPacketUtc.HasValue && (utcNow - _lastHrPacketUtc.Value) <= HealthyHeartbeatWindow);
        var accFresh = !expectAcc || (_lastAccPacketUtc.HasValue && (utcNow - _lastAccPacketUtc.Value) <= HealthyHeartbeatWindow);

        return hrFresh && accFresh ? DataHealthStatus.Healthy : DataHealthStatus.Stalled;
    }

    private string? CheckStream(string streamName, DateTime? lastPacketUtc, DateTime startedUtc, DateTime utcNow)
    {
        if (!lastPacketUtc.HasValue)
        {
            var elapsed = utcNow - startedUtc;
            if (elapsed > InitialNoDataTimeout)
                return $"{streamName} stream received zero packets for {elapsed.TotalSeconds:F1}s after connect (limit {InitialNoDataTimeout.TotalSeconds:F0}s)";
            return null;
        }

        var silence = utcNow - lastPacketUtc.Value;
        if (silence > MidSessionSilenceTimeout)
            return $"{streamName} stream silent for {silence.TotalSeconds:F1}s mid-session (limit {MidSessionSilenceTimeout.TotalSeconds:F0}s)";

        return null;
    }
}

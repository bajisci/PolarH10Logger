using PolarH10.Protocol;
using PolarH10.Protocol.Models;
using Xunit;

namespace PolarH10.Protocol.Tests;

public sealed class ReliabilityTests
{
    [Fact]
    public void ReconnectPolicy_UsesBoundedBackoffAndResetsCleanly()
    {
        var policy = new ReconnectPolicy();

        Assert.Equal(TimeSpan.FromSeconds(2), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(4), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(8), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(15), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(30), policy.NextDelay());
        Assert.Equal(TimeSpan.FromSeconds(30), policy.NextDelay());
        Assert.Equal(6, policy.ConsecutiveFailures);

        policy.Reset();
        Assert.Equal(0, policy.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromSeconds(2), policy.NextDelay());
    }

    [Fact]
    public void WatchdogTracker_DetectsStartupZeroDataAndMidSessionSilence()
    {
        var watchdog = new WatchdogTracker(
            initialNoDataTimeout: TimeSpan.FromSeconds(15),
            midSessionSilenceTimeout: TimeSpan.FromSeconds(20),
            healthyHeartbeatWindow: TimeSpan.FromSeconds(3));

        var t0 = new DateTime(2026, 12, 17, 23, 0, 0, DateTimeKind.Utc);
        watchdog.OnStreamStarted(t0);

        // At +10s with no packets yet: not tripped yet, but UI heartbeat shows Stalled
        Assert.Null(watchdog.EvaluateStallReason(t0.AddSeconds(10), expectHr: true, expectAcc: true));
        Assert.Equal(DataHealthStatus.Stalled, watchdog.EvaluateHealth(PolarConnectionState.Recording, t0.AddSeconds(10), true, true));

        // At +16s with zero packets: startup watchdog trips
        var startupTrip = watchdog.EvaluateStallReason(t0.AddSeconds(16), expectHr: true, expectAcc: true);
        Assert.NotNull(startupTrip);
        Assert.Contains("HR/RR", startupTrip);

        // Packets arrive on both streams -> healthy
        watchdog.RecordHrPacket(t0.AddSeconds(16));
        watchdog.RecordAccPacket(t0.AddSeconds(16));
        Assert.Null(watchdog.EvaluateStallReason(t0.AddSeconds(18), expectHr: true, expectAcc: true));
        Assert.Equal(DataHealthStatus.Healthy, watchdog.EvaluateHealth(PolarConnectionState.Recording, t0.AddSeconds(18), true, true));

        // HR keeps arriving, but ACC goes silent for >20s -> ACC watchdog trips!
        watchdog.RecordHrPacket(t0.AddSeconds(37));
        var accTrip = watchdog.EvaluateStallReason(t0.AddSeconds(37), expectHr: true, expectAcc: true);
        Assert.NotNull(accTrip);
        Assert.Contains("ACC", accTrip);
    }

    [Fact]
    public void DiagnosticLogWriter_AppendsStructuredTimestampedLines()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "PolarH10DiagTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSystemSessionOutputStore(tempDir);
            var log = new DiagnosticLogWriter(store);
            log.Log("BLE", "Connected status=0 rssi=-64");
            log.Log("PMD", "ACC started 25Hz 16-bit 8G");

            var lines = File.ReadAllLines(Path.Combine(tempDir, DiagnosticLogWriter.DefaultLogFileName));
            Assert.Equal(2, lines.Length);
            Assert.Contains("[BLE] Connected status=0 rssi=-64", lines[0]);
            Assert.Contains("[PMD] ACC started 25Hz 16-bit 8G", lines[1]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

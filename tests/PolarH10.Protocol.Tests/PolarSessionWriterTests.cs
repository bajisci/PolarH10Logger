using System.Text.RegularExpressions;
using PolarH10.Protocol;
using PolarH10.Protocol.Models;
using Xunit;

namespace PolarH10.Protocol.Tests;

public sealed class PolarSessionWriterTests
{
    // Exact regex from RdiCalculator.Core.Parsing.PolarLogParser.TryClassifyPolarFile
    private static readonly Regex ConsumerPolarFilenameRegex =
        new(@"(\d{8})_(\d{6})_(ACC|RR)\.(txt|csv)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [Fact]
    public void RecordingConfig_RequiresHrCharacteristic_WhenOnlyRrIsEnabled()
    {
        // Regression test for Polar Sensor Logger's bug where unchecking HR silently starves RR
        var cfg = new RecordingConfig("AA:BB:CC:DD:EE:FF", "Polar H10 12345678", "12345678", LogRr: true, LogAcc: true, LogHr: false);
        Assert.True(cfg.RequiresHrCharacteristic);
    }

    [Fact]
    public void Writer_ProducesExactDropInCompatible_RR_ACC_Files()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "PolarH10Tests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSystemSessionOutputStore(tempDir);
            var cfg = new RecordingConfig("AA:BB:CC:DD:EE:FF", "Polar H10 12345678", "12345678", LogRr: true, LogAcc: true, LogHr: false);

            var t0 = new DateTime(2026, 12, 14, 22, 50, 20, 672, DateTimeKind.Local);
            using (var writer = new PolarSessionWriter(store, cfg))
            {
                var rrPacket = new HrMeasurementPacket(
                    new HrSample(t0.AddMilliseconds(691), 86, true, null),
                    [
                        new RrSample(t0, 691, 691.40625, 708),
                        new RrSample(t0.AddMilliseconds(691), 702, 702.1484375, 719),
                    ]);
                writer.WriteHrMeasurement(rrPacket);

                writer.WriteAccSamples(
                [
                    new AccSample(new DateTime(2026, 12, 14, 22, 50, 21, 757), 599616097687917568UL, -262, -962, -108),
                    new AccSample(new DateTime(2026, 12, 14, 22, 50, 21, 797), 599616097727917568UL, -262, -964, -110),
                ]);

                var seg = writer.GetActiveSegmentInfo();
                Assert.Equal(1, seg.SegmentIndex);
                Assert.Equal("Polar_H10_12345678_20261214_225020_RR.txt", seg.RrFileName);
                Assert.Equal("Polar_H10_12345678_20261214_225020_ACC.txt", seg.AccFileName);
                Assert.Null(seg.HrFileName);
                Assert.Matches(ConsumerPolarFilenameRegex, seg.RrFileName!);
                Assert.Matches(ConsumerPolarFilenameRegex, seg.AccFileName!);
            }

            var rrLines = File.ReadAllLines(Path.Combine(tempDir, "Polar_H10_12345678_20261214_225020_RR.txt"));
            Assert.Equal(
            [
                "Phone timestamp;RR-interval [ms]",
                "2026-12-14T22:50:20.672;691",
                "2026-12-14T22:50:21.363;702",
            ], rrLines);

            var accLines = File.ReadAllLines(Path.Combine(tempDir, "Polar_H10_12345678_20261214_225020_ACC.txt"));
            Assert.Equal(
            [
                "Phone timestamp;sensor timestamp [ns];X [mg];Y [mg];Z [mg]",
                "2026-12-14T22:50:21.757;599616097687917568;-262;-962;-108",
                "2026-12-14T22:50:21.797;599616097727917568;-262;-964;-110",
            ], accLines);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Writer_RotatesSegmentFiles_OnGapExceeding5Seconds_AndOnExplicitReconnect()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "PolarH10SegTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSystemSessionOutputStore(tempDir);
            var cfg = new RecordingConfig("AA:BB:CC:DD:EE:FF", "Polar H10 12345678", "12345678", LogRr: true, LogAcc: true, LogHr: true, SegmentRotationGapSeconds: 5.0);

            var t0 = new DateTime(2026, 12, 15, 01, 20, 00, 100, DateTimeKind.Local);
            using (var writer = new PolarSessionWriter(store, cfg))
            {
                // Segment 1
                writer.WriteHrMeasurement(new HrMeasurementPacket(
                    new HrSample(t0, 60, true, null),
                    [new RrSample(t0, 1000, 1000.0, 1024)]));
                Assert.Equal(1, writer.SegmentIndex);

                // +2s (within 5s threshold -> stays in segment 1)
                var t1 = t0.AddSeconds(2);
                writer.WriteHrMeasurement(new HrMeasurementPacket(
                    new HrSample(t1, 61, true, null),
                    [new RrSample(t1, 980, 980.0, 1004)]));
                Assert.Equal(1, writer.SegmentIndex);

                // +10s gap -> auto-rotates to Segment 2
                var t2 = t1.AddSeconds(10);
                writer.WriteHrMeasurement(new HrMeasurementPacket(
                    new HrSample(t2, 59, true, null),
                    [new RrSample(t2, 1015, 1015.0, 1039)]));
                Assert.Equal(2, writer.SegmentIndex);

                // Explicit reconnect rotation even within same second -> rotates to Segment 3 with bumped filename timestamp
                writer.RequestSegmentRotation();
                writer.WriteHrMeasurement(new HrMeasurementPacket(
                    new HrSample(t2.AddMilliseconds(200), 58, true, null),
                    [new RrSample(t2.AddMilliseconds(200), 1030, 1030.0, 1055)]));
                Assert.Equal(3, writer.SegmentIndex);
            }

            var rrFiles = Directory.GetFiles(tempDir, "*_RR.txt").Select(Path.GetFileName).OrderBy(x => x).ToArray();
            var accFiles = Directory.GetFiles(tempDir, "*_ACC.txt").Select(Path.GetFileName).OrderBy(x => x).ToArray();
            var hrFiles = Directory.GetFiles(tempDir, "*_HR.txt").Select(Path.GetFileName).OrderBy(x => x).ToArray();

            Assert.Equal(3, rrFiles.Length);
            Assert.Equal(3, accFiles.Length);
            Assert.Equal(3, hrFiles.Length);
            Assert.All(rrFiles, f => Assert.Matches(ConsumerPolarFilenameRegex, f!));
            Assert.All(accFiles, f => Assert.Matches(ConsumerPolarFilenameRegex, f!));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Writer_ClampsPacketEdgeJitterMonotonically_ForRrAndAcc()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "PolarH10MonoTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSystemSessionOutputStore(tempDir);
            var cfg = new RecordingConfig("AA:BB:CC:DD:EE:FF", "Polar H10 21402335", "21402335", LogRr: true, LogAcc: true, LogHr: false);

            var t0 = new DateTime(2026, 12, 18, 01, 00, 00, 500, DateTimeKind.Local);
            using (var writer = new PolarSessionWriter(store, cfg))
            {
                // Packet 1 ACC ends at .540
                writer.WriteAccSamples(
                [
                    new AccSample(t0, 1_000_000_000UL, 0, 0, 1000),
                    new AccSample(t0.AddMilliseconds(40), 1_040_000_000UL, 0, 0, 1000),
                ]);

                // Packet 2 arrives 15ms early due to BLE jitter -> first sample back-calculated to .525 (< .540!)
                writer.WriteAccSamples(
                [
                    new AccSample(t0.AddMilliseconds(25), 1_080_000_000UL, 0, 0, 1000),
                    new AccSample(t0.AddMilliseconds(65), 1_120_000_000UL, 0, 0, 1000),
                ]);

                // RR packet 1 at .500, packet 2 back-calculated to .495 due to BLE jitter
                writer.WriteHrMeasurement(new HrMeasurementPacket(
                    new HrSample(t0, 60, true, null),
                    [new RrSample(t0, 1000, 1000.0, 1024)]));
                writer.WriteHrMeasurement(new HrMeasurementPacket(
                    new HrSample(t0.AddMilliseconds(995), 60, true, null),
                    [
                        new RrSample(t0.AddMilliseconds(-5), 990, 990.0, 1014),
                        new RrSample(t0.AddMilliseconds(995), 1000, 1000.0, 1024),
                    ]));
            }

            var accLines = File.ReadAllLines(Directory.GetFiles(tempDir, "*_ACC.txt").Single()).Skip(1).ToArray();
            var accTimes = accLines.Select(l => DateTime.Parse(l.Split(';')[0])).ToArray();
            for (var i = 1; i < accTimes.Length; i++)
                Assert.True(accTimes[i] > accTimes[i - 1], $"ACC timestamp went backwards at index {i}: {accTimes[i - 1]:O} -> {accTimes[i]:O}");
            Assert.Equal(t0.AddMilliseconds(41), accTimes[2]); // clamped to prev + 1ms
            Assert.Equal(t0.AddMilliseconds(65), accTimes[3]); // immediately snaps back to true wall-clock

            var rrLines = File.ReadAllLines(Directory.GetFiles(tempDir, "*_RR.txt").Single()).Skip(1).ToArray();
            var rrTimes = rrLines.Select(l => DateTime.Parse(l.Split(';')[0])).ToArray();
            for (var i = 1; i < rrTimes.Length; i++)
                Assert.True(rrTimes[i] > rrTimes[i - 1], $"RR timestamp went backwards at index {i}: {rrTimes[i - 1]:O} -> {rrTimes[i]:O}");
            Assert.Equal(t0.AddMilliseconds(1), rrTimes[1]);
            Assert.Equal(t0.AddMilliseconds(995), rrTimes[2]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}

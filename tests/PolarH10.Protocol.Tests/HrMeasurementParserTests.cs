using PolarH10.Protocol;
using PolarH10.Protocol.Models;
using Xunit;

namespace PolarH10.Protocol.Tests;

public sealed class HrMeasurementParserTests
{
    [Fact]
    public void Parse_8BitHr_SingleRrInterval_Converts1024TicksToMs()
    {
        // flags = 0x16: 8-bit HR (0), sensor contact supported+detected (0x06), RR present (0x10)
        // HR = 62 bpm
        // RR = 708 ticks -> 708 * 1000 / 1024 = 691.40625 ms -> 691 ms
        byte[] payload = [0x16, 62, 0xC4, 0x02];
        var arrival = new DateTime(2026, 12, 17, 22, 50, 20, 672, DateTimeKind.Local);

        var packet = HrMeasurementParser.Parse(payload, arrival);

        Assert.Equal(62, packet.HeartRate.HeartRateBpm);
        Assert.True(packet.HeartRate.SensorContactDetected);
        Assert.Null(packet.HeartRate.EnergyExpendedKj);
        Assert.Single(packet.RrSamples);
        Assert.Equal(691, packet.RrSamples[0].IntervalMs);
        Assert.Equal(708, packet.RrSamples[0].RawTicks1024);
        Assert.Equal(arrival, packet.RrSamples[0].PhoneTimestampLocal);
    }

    [Fact]
    public void Parse_16BitHr_WithEnergyExpended_AndMultipleRrIntervals_BackCalculatesTimestamps()
    {
        // flags = 0x19: 16-bit HR (0x01) + Energy Expended (0x08) + RR present (0x10)
        // HR = 260 (0x0104)
        // Energy = 500 kJ (0x01F4)
        // RR0 = 1024 ticks (1000.0 ms), RR1 = 512 ticks (500.0 ms), RR2 = 768 ticks (750.0 ms)
        byte[] payload =
        [
            0x19,
            0x04, 0x01,
            0xF4, 0x01,
            0x00, 0x04, // 1024 -> 1000 ms
            0x00, 0x02, // 512  -> 500 ms
            0x00, 0x03, // 768  -> 750 ms
        ];

        var arrival = new DateTime(2026, 12, 17, 23, 0, 10, 0, DateTimeKind.Local);
        var packet = HrMeasurementParser.Parse(payload, arrival);

        Assert.Equal(260, packet.HeartRate.HeartRateBpm);
        Assert.Null(packet.HeartRate.SensorContactDetected);
        Assert.Equal(500, packet.HeartRate.EnergyExpendedKj);
        Assert.Equal(3, packet.RrSamples.Count);

        Assert.Equal(1000, packet.RrSamples[0].IntervalMs);
        Assert.Equal(500, packet.RrSamples[1].IntervalMs);
        Assert.Equal(750, packet.RrSamples[2].IntervalMs);

        // RR2 anchored at arrival; RR1 is 750ms earlier; RR0 is 500+750=1250ms earlier
        Assert.Equal(arrival.AddMilliseconds(-1250), packet.RrSamples[0].PhoneTimestampLocal);
        Assert.Equal(arrival.AddMilliseconds(-750), packet.RrSamples[1].PhoneTimestampLocal);
        Assert.Equal(arrival, packet.RrSamples[2].PhoneTimestampLocal);
    }

    [Fact]
    public void Parse_NoRrFlag_ReturnsEmptyRrList()
    {
        byte[] payload = [0x04, 58]; // sensor contact supported, NOT detected
        var arrival = new DateTime(2026, 12, 17, 23, 0, 0, DateTimeKind.Local);

        var packet = HrMeasurementParser.Parse(payload, arrival);

        Assert.Equal(58, packet.HeartRate.HeartRateBpm);
        Assert.False(packet.HeartRate.SensorContactDetected);
        Assert.Empty(packet.RrSamples);
    }

    [Fact]
    public void Parse_TooShort_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() => HrMeasurementParser.Parse([0x00], DateTime.Now));
        Assert.False(HrMeasurementParser.TryParse([0x01, 0x3C], DateTime.Now, out _));
    }

    [Theory]
    [InlineData("Polar H10 12345678", "AA:BB:CC:DD:EE:FF", "12345678")]
    [InlineData("Polar H10 a1b2c3d4", null, "A1B2C3D4")]
    [InlineData(null, "AA:BB:CC:DD:EE:FF", "CCDDEEFF")]
    [InlineData("", "", "UNKNOWN")]
    public void ExtractDeviceId_ParsesNameOrFallsBackToMac(string? name, string? mac, string expected)
    {
        Assert.Equal(expected, BleConstants.ExtractDeviceId(name, mac));
    }
}

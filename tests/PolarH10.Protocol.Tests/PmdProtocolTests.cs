using System.Buffers.Binary;
using PolarH10.Protocol;
using PolarH10.Protocol.Models;
using Xunit;

namespace PolarH10.Protocol.Tests;

public sealed class PmdProtocolTests
{
    [Fact]
    public void BuildCommands_ProduceExactPolarPmdBytes()
    {
        Assert.Equal([0x01, 0x02], PmdProtocol.BuildGetSettingsCommand(PmdMeasurementType.Acc));
        Assert.Equal([0x03, 0x02], PmdProtocol.BuildStopCommand(PmdMeasurementType.Acc));

        var start = PmdProtocol.BuildStartAccCommand(new PmdAccSettings(25, 16, 8));
        byte[] expected =
        [
            0x02, 0x02,
            0x00, 0x01, 0x19, 0x00, // 25 Hz
            0x01, 0x01, 0x10, 0x00, // 16-bit
            0x02, 0x01, 0x08, 0x00, // 8G
        ];
        Assert.Equal(expected, start);
    }

    [Fact]
    public void ParseControlResponse_AndAvailableSettings_NegotiatesPreferredAccConfig()
    {
        // Polar H10 GetSettings response:
        // Header 0xF0, Op 0x01, Type 0x02 (ACC), Status 0x00 (SUCCESS), More 0x00,
        // TLV: SampleRate [25, 50, 100, 200], Resolution [16], Range [2, 4, 8]
        byte[] responseBytes =
        [
            0xF0, 0x01, 0x02, 0x00, 0x00,
            0x00, 0x04, 0x19, 0x00, 0x32, 0x00, 0x64, 0x00, 0xC8, 0x00,
            0x01, 0x01, 0x10, 0x00,
            0x02, 0x03, 0x02, 0x00, 0x04, 0x00, 0x08, 0x00,
        ];

        var resp = PmdProtocol.ParseControlResponse(responseBytes);
        Assert.True(resp.IsSuccess);
        Assert.Equal(PmdOpCode.GetMeasurementSettings, resp.OpCode);
        Assert.Equal(PmdMeasurementType.Acc, resp.MeasurementType);
        Assert.False(resp.HasMore);

        var available = PmdProtocol.ParseAvailableSettings(resp.Parameters);
        Assert.Equal([25, 50, 100, 200], available.SampleRates);
        Assert.Equal([16], available.Resolutions);
        Assert.Equal([2, 4, 8], available.Ranges);

        var selected = PmdProtocol.SelectBestAccSettings(available, preferredSampleRateHz: 25, preferredResolutionBits: 16, preferredRangeG: 8);
        Assert.Equal(25, selected.SampleRateHz);
        Assert.Equal(16, selected.ResolutionBits);
        Assert.Equal(8, selected.RangeG);
        Assert.Null(selected.Channels);
    }

    [Fact]
    public void ParseControlResponse_DetectsAlreadyInState()
    {
        byte[] responseBytes = [0xF0, 0x02, 0x02, 0x06];
        var resp = PmdProtocol.ParseControlResponse(responseBytes);

        Assert.False(resp.IsSuccess);
        Assert.True(resp.IsAlreadyInState);
        Assert.Equal(PmdResponseStatus.AlreadyInState, resp.Status);
    }

    [Fact]
    public void ParseStartResponseFactor_ExtractsIeee754Float()
    {
        var factorBytes = new byte[6];
        factorBytes[0] = (byte)PmdSettingType.Factor;
        factorBytes[1] = 0x01;
        BinaryPrimitives.WriteSingleLittleEndian(factorBytes.AsSpan(2, 4), 0.000244140625f);

        var factor = PmdProtocol.ParseStartResponseFactor(factorBytes);
        Assert.Equal(0.000244140625f, factor, precision: 8);
        Assert.Equal(1.0f, PmdProtocol.ParseStartResponseFactor([]));
    }

    [Fact]
    public void ParseAccDataPacket_RawType1_16Bit_MatchesPolarSdkVector()
    {
        // Polar BLE SDK AccDataTest raw TYPE_1 vector:
        // timestamp = 2,000,000,000 ns (00 94 35 77 00 00 00 00), frameType = 0x01
        // sample 0: (-9, -1, 999), sample 1: (-8, -2, 997)
        byte[] packet =
        [
            0x02,
            0x00, 0x94, 0x35, 0x77, 0x00, 0x00, 0x00, 0x00,
            0x01,
            0xF7, 0xFF, 0xFF, 0xFF, 0xE7, 0x03,
            0xF8, 0xFF, 0xFE, 0xFF, 0xE5, 0x03,
        ];

        var arrival = new DateTime(2026, 12, 17, 22, 50, 27, 797, DateTimeKind.Local);
        var parsed = PmdProtocol.ParseAccDataPacket(packet, arrival, sampleRateHz: 25);

        Assert.False(parsed.IsCompressed);
        Assert.Equal(2_000_000_000UL, parsed.FrameTimestampNs);
        Assert.Equal(2, parsed.Samples.Count);

        Assert.Equal((-9, -1, 999), (parsed.Samples[0].X, parsed.Samples[0].Y, parsed.Samples[0].Z));
        Assert.Equal((-8, -2, 997), (parsed.Samples[1].X, parsed.Samples[1].Y, parsed.Samples[1].Z));

        // 25 Hz -> 40,000,000 ns (40 ms) per sample; last sample anchored at frameTimestampNs & arrival
        Assert.Equal(1_960_000_000UL, parsed.Samples[0].SensorTimestampNs);
        Assert.Equal(2_000_000_000UL, parsed.Samples[1].SensorTimestampNs);
        Assert.Equal(arrival.AddMilliseconds(-40), parsed.Samples[0].PhoneTimestampLocal);
        Assert.Equal(arrival, parsed.Samples[1].PhoneTimestampLocal);
    }

    [Fact]
    public void ParseAccDataPacket_RawType0_AndType2_DecodeSignedValues()
    {
        // TYPE_0 (int8): (-10, 0, 120)
        byte[] raw8 = [0x02, 0x00, 0xCA, 0x9A, 0x3B, 0x00, 0x00, 0x00, 0x00, 0x00, 0xF6, 0x00, 0x78];
        var p8 = PmdProtocol.ParseAccDataPacket(raw8, DateTime.Now, 25);
        Assert.Single(p8.Samples);
        Assert.Equal((-10, 0, 120), (p8.Samples[0].X, p8.Samples[0].Y, p8.Samples[0].Z));

        // TYPE_2 (int24 LE): (-262 = 0xFFFEFA, -962 = 0xFFFC3E, 1000 = 0x0003E8)
        byte[] raw24 =
        [
            0x02, 0x00, 0xCA, 0x9A, 0x3B, 0x00, 0x00, 0x00, 0x00, 0x02,
            0xFA, 0xFE, 0xFF,
            0x3E, 0xFC, 0xFF,
            0xE8, 0x03, 0x00,
        ];
        var p24 = PmdProtocol.ParseAccDataPacket(raw24, DateTime.Now, 25);
        Assert.Single(p24.Samples);
        Assert.Equal((-262, -962, 1000), (p24.Samples[0].X, p24.Samples[0].Y, p24.Samples[0].Z));
    }

    [Fact]
    public void ParseAccDataPacket_CompressedType1_0x81_MatchesOfficialPolarSdkVector()
    {
        // Official Polar BLE SDK AccDataTest compressed TYPE_1 (0x81) vector:
        // Ref sample: (-15, 20, 1008) = F1 FF 14 00 F0 03
        // Delta header: deltaSize=6 bits, sampleCount=1
        // Delta bytes: 7B 0F 08 -> dx=-5, dy=-3, dz=0 -> (-20, 17, 1008)
        byte[] packet =
        [
            0x02,
            0x65, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x81,
            0xF1, 0xFF, 0x14, 0x00, 0xF0, 0x03,
            0x06, 0x01, 0x7B, 0x0F, 0x08,
        ];

        var arrival = new DateTime(2026, 12, 17, 22, 55, 0, 0, DateTimeKind.Local);
        var parsed = PmdProtocol.ParseAccDataPacket(packet, arrival, sampleRateHz: 25, previousFrameTimestampNs: 100UL);

        Assert.True(parsed.IsCompressed);
        Assert.Equal(2, parsed.Samples.Count);
        Assert.Equal((-15, 20, 1008), (parsed.Samples[0].X, parsed.Samples[0].Y, parsed.Samples[0].Z));
        Assert.Equal((-20, 17, 1008), (parsed.Samples[1].X, parsed.Samples[1].Y, parsed.Samples[1].Z));
        Assert.Equal(100UL, parsed.Samples[0].SensorTimestampNs);
        Assert.Equal(101UL, parsed.Samples[1].SensorTimestampNs);
    }

    [Fact]
    public void ParseAccDataPacket_Compressed0x80_MultiDeltaFrames_RoundTripsExactSamples()
    {
        // Synthetic multi-delta-frame packet with frameType 0x80:
        // Ref: (-262, -962, -108)
        // Subframe 1 (5-bit signed, 3 samples): deltas (+1,-2,+3), (-16,+15,-1), (0,0,0)
        // Subframe 2 (0-bit, 2 identical samples)
        // Subframe 3 (10-bit signed, 2 samples): deltas (-200,+300,-50), (+50,-100,+25)
        var expected = new List<(int X, int Y, int Z)>
        {
            (-262, -962, -108),
            (-261, -964, -105),
            (-277, -949, -106),
            (-277, -949, -106),
            (-277, -949, -106),
            (-277, -949, -106),
            (-477, -649, -156),
            (-427, -749, -131),
        };

        var payload = new List<byte>
        {
            0x02, // ACC
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // placeholder timestamp
            0x80, // delta-compressed frame
        };

        // Write timestamp = 599616097727917568 ns
        const ulong frameTs = 599_616_097_727_917_568UL;
        var tsBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(tsBytes, frameTs);
        for (var i = 0; i < 8; i++)
            payload[1 + i] = tsBytes[i];

        // Ref sample (-262, -962, -108)
        var refBytes = new byte[6];
        BinaryPrimitives.WriteInt16LittleEndian(refBytes.AsSpan(0, 2), -262);
        BinaryPrimitives.WriteInt16LittleEndian(refBytes.AsSpan(2, 2), -962);
        BinaryPrimitives.WriteInt16LittleEndian(refBytes.AsSpan(4, 2), -108);
        payload.AddRange(refBytes);

        // Subframe 1: 5-bit signed deltas
        payload.Add(5); // deltaSizeBits
        payload.Add(3); // sampleCount
        payload.AddRange(PackSignedDeltasLsbFirst(5, [1, -2, 3, -16, 15, -1, 0, 0, 0]));

        // Subframe 2: 0-bit repeated samples
        payload.Add(0);
        payload.Add(2);

        // Subframe 3: 10-bit signed deltas
        payload.Add(10);
        payload.Add(2);
        payload.AddRange(PackSignedDeltasLsbFirst(10, [-200, 300, -50, 50, -100, 25]));

        var arrival = new DateTime(2026, 12, 17, 22, 50, 27, 797, DateTimeKind.Local);
        var parsed = PmdProtocol.ParseAccDataPacket([.. payload], arrival, sampleRateHz: 25);

        Assert.Equal(expected.Count, parsed.Samples.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], (parsed.Samples[i].X, parsed.Samples[i].Y, parsed.Samples[i].Z));
            var expectedTs = frameTs - (ulong)((expected.Count - 1 - i) * 40_000_000L);
            Assert.Equal(expectedTs, parsed.Samples[i].SensorTimestampNs);
        }
    }

    private static byte[] PackSignedDeltasLsbFirst(int bitWidth, int[] values)
    {
        var totalBits = values.Length * bitWidth;
        var result = new byte[(totalBits + 7) / 8];
        var bitPos = 0;

        foreach (var v in values)
        {
            var raw = unchecked((uint)v);
            for (var i = 0; i < bitWidth; i++)
            {
                if (((raw >> i) & 1U) != 0)
                    result[bitPos >> 3] |= (byte)(1 << (bitPos & 7));
                bitPos++;
            }
        }

        return result;
    }
}

using System.Buffers.Binary;
using PolarH10.Protocol.Models;

namespace PolarH10.Protocol;

/// <summary>
/// Polar Measurement Data (PMD) protocol encoder and decoder for Polar H10 Accelerometer streaming.
/// Supports control point queries/start/stop, TLV setting negotiation, and both raw (0x00/0x01/0x02)
/// and delta-compressed (0x80/0x81) ACC data frames.
/// </summary>
public static class PmdProtocol
{
    private const int MinDataFrameHeaderBytes = 10;
    private const int AccChannels = 3;

    /// <summary>
    /// Builds a PMD Control Point Get Measurement Settings command (e.g. [0x01, 0x02] for ACC).
    /// </summary>
    public static byte[] BuildGetSettingsCommand(PmdMeasurementType measurementType = PmdMeasurementType.Acc) =>
        [(byte)PmdOpCode.GetMeasurementSettings, (byte)measurementType];

    /// <summary>
    /// Builds a PMD Control Point Stop Measurement command (e.g. [0x03, 0x02] for ACC).
    /// </summary>
    public static byte[] BuildStopCommand(PmdMeasurementType measurementType = PmdMeasurementType.Acc) =>
        [(byte)PmdOpCode.StopMeasurement, (byte)measurementType];

    /// <summary>
    /// Builds a PMD Control Point Request Measurement Start command for ACC with TLV settings.
    /// </summary>
    public static byte[] BuildStartAccCommand(PmdAccSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var bytes = new List<byte>(18)
        {
            (byte)PmdOpCode.RequestMeasurementStart,
            (byte)PmdMeasurementType.Acc,

            // Sample Rate (type 0x00, count 1, uint16 LE)
            (byte)PmdSettingType.SampleRate,
            0x01,
            (byte)(settings.SampleRateHz & 0xFF),
            (byte)((settings.SampleRateHz >> 8) & 0xFF),

            // Resolution (type 0x01, count 1, uint16 LE)
            (byte)PmdSettingType.Resolution,
            0x01,
            (byte)(settings.ResolutionBits & 0xFF),
            (byte)((settings.ResolutionBits >> 8) & 0xFF),

            // Range (type 0x02, count 1, uint16 LE)
            (byte)PmdSettingType.Range,
            0x01,
            (byte)(settings.RangeG & 0xFF),
            (byte)((settings.RangeG >> 8) & 0xFF),
        };

        if (settings.Channels.HasValue)
        {
            bytes.Add((byte)PmdSettingType.Channels);
            bytes.Add(0x01);
            bytes.Add((byte)(settings.Channels.Value & 0xFF));
        }

        return [.. bytes];
    }

    /// <summary>
    /// Parses a PMD Control Point indication packet (starting with 0xF0).
    /// Layout: [0xF0, opCode, measurementType, status, (if status==0: more, parameters...)]
    /// </summary>
    public static PmdControlResponse ParseControlResponse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
            throw new FormatException($"PMD Control Point response too short: {data.Length} bytes.");

        if (data[0] != BleConstants.PmdControlPointResponseHeader)
            throw new FormatException($"Unexpected PMD Control Point response header: 0x{data[0]:X2}.");

        var opCode = (PmdOpCode)data[1];
        var measurementType = (PmdMeasurementType)data[2];
        var rawStatus = data[3];
        var status = Enum.IsDefined(typeof(PmdResponseStatus), (int)rawStatus)
            ? (PmdResponseStatus)rawStatus
            : PmdResponseStatus.UnknownError;

        var hasMore = false;
        byte[] parameters = [];

        if (status == PmdResponseStatus.Success)
        {
            hasMore = data.Length > 4 && data[4] != 0;
            if (data.Length > 5)
                parameters = data[5..].ToArray();
        }

        return new PmdControlResponse(data[0], opCode, measurementType, status, hasMore, parameters);
    }

    /// <summary>
    /// Parses TLV settings from a GetMeasurementSettings (0x01) response parameter payload.
    /// </summary>
    public static PmdAvailableSettings ParseAvailableSettings(ReadOnlySpan<byte> parameters)
    {
        if (parameters.Length < 2)
            return PmdAvailableSettings.Empty;

        var sampleRates = new SortedSet<int>();
        var resolutions = new SortedSet<int>();
        var ranges = new SortedSet<int>();
        var channels = new SortedSet<int>();

        var offset = 0;
        while (offset + 2 <= parameters.Length)
        {
            var typeId = parameters[offset++];
            var count = parameters[offset++];
            var fieldSize = GetSettingFieldSize(typeId);
            if (fieldSize <= 0)
                break; // Unknown setting type; stop safely rather than misaligning remaining bytes

            for (var i = 0; i < count; i++)
            {
                if (offset + fieldSize > parameters.Length)
                    return new PmdAvailableSettings([.. sampleRates], [.. resolutions], [.. ranges], [.. channels]);

                var val = ReadLittleEndianInt(parameters.Slice(offset, fieldSize));
                offset += fieldSize;

                switch ((PmdSettingType)typeId)
                {
                    case PmdSettingType.SampleRate:
                        sampleRates.Add(val);
                        break;
                    case PmdSettingType.Resolution:
                        resolutions.Add(val);
                        break;
                    case PmdSettingType.Range:
                        ranges.Add(val);
                        break;
                    case PmdSettingType.Channels:
                        channels.Add(val);
                        break;
                }
            }
        }

        return new PmdAvailableSettings([.. sampleRates], [.. resolutions], [.. ranges], [.. channels]);
    }

    /// <summary>
    /// Extracts the optional IEEE-754 float scaling factor from a StartMeasurement (0x02) response payload.
    /// Returns 1.0f if not present.
    /// </summary>
    public static float ParseStartResponseFactor(ReadOnlySpan<byte> parameters)
    {
        var offset = 0;
        while (offset + 2 <= parameters.Length)
        {
            var typeId = parameters[offset++];
            var count = parameters[offset++];
            var fieldSize = GetSettingFieldSize(typeId);
            if (fieldSize <= 0)
                break;

            for (var i = 0; i < count; i++)
            {
                if (offset + fieldSize > parameters.Length)
                    return 1.0f;

                if (typeId == (byte)PmdSettingType.Factor && fieldSize == 4)
                {
                    var factor = BinaryPrimitives.ReadSingleLittleEndian(parameters.Slice(offset, 4));
                    return float.IsFinite(factor) && factor > 0f ? factor : 1.0f;
                }

                offset += fieldSize;
            }
        }

        return 1.0f;
    }

    /// <summary>
    /// Chooses the best firmware-supported ACC settings from a GetMeasurementSettings query.
    /// Prefers requested sample rate (default 25 Hz), 16-bit resolution, and 8G (falling back to 2G/4G).
    /// </summary>
    public static PmdAccSettings SelectBestAccSettings(
        PmdAvailableSettings available,
        int preferredSampleRateHz = 25,
        int preferredResolutionBits = 16,
        int preferredRangeG = 8)
    {
        var rate = ChooseSampleRate(available.SampleRates, preferredSampleRateHz);
        var resolution = ChooseResolution(available.Resolutions, preferredResolutionBits);
        var range = ChooseRange(available.Ranges, preferredRangeG);
        int? channels = available.Channels.Count > 0
            ? (available.Channels.Contains(3) ? 3 : available.Channels[^1])
            : null;

        return new PmdAccSettings(rate, resolution, range, channels, 1.0f);
    }

    /// <summary>
    /// Decodes a Polar PMD ACC Data notification packet (raw types 0x00/0x01/0x02 and
    /// delta-compressed types 0x80/0x81) into raw unmodified milli-g samples with interpolated
    /// sensor nanosecond and phone local timestamps.
    /// </summary>
    public static AccDataPacket ParseAccDataPacket(
        ReadOnlySpan<byte> data,
        DateTime packetArrivalLocal,
        int sampleRateHz,
        ulong previousFrameTimestampNs = 0,
        float factor = 1.0f)
    {
        if (data.Length < MinDataFrameHeaderBytes)
            throw new FormatException($"PMD ACC data packet too short: {data.Length} bytes.");

        if (data[0] != (byte)PmdMeasurementType.Acc)
            throw new FormatException($"Expected PMD ACC measurement type 0x02, got 0x{data[0]:X2}.");

        var frameTimestampNs = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(1, 8));
        var frameTypeByte = data[9];
        var isCompressed = (frameTypeByte & BleConstants.PmdDeltaFrameBitMask) != 0;
        var baseFrameType = (byte)(frameTypeByte & BleConstants.PmdFrameTypeBitMask);
        var payload = data[MinDataFrameHeaderBytes..];

        if (payload.IsEmpty)
            throw new FormatException("PMD ACC data payload is empty.");

        List<(int X, int Y, int Z)> rawTriples;
        if (isCompressed)
        {
            rawTriples = baseFrameType switch
            {
                0 => DecodeCompressedAcc(payload, scaleFactor: factor != 1.0f ? factor * 1000.0f : 1.0f),
                1 => DecodeCompressedAcc(payload, scaleFactor: factor),
                _ => throw new NotSupportedException($"Unsupported compressed PMD ACC frame type: 0x{frameTypeByte:X2}."),
            };
        }
        else
        {
            var bytesPerAxis = baseFrameType switch
            {
                0 => 1,
                1 => 2,
                2 => 3,
                _ => throw new NotSupportedException($"Unsupported raw PMD ACC frame type: 0x{frameTypeByte:X2}."),
            };
            rawTriples = DecodeRawAcc(payload, bytesPerAxis, factor);
        }

        var timestampsNs = InterpolateSensorTimestampsNs(
            previousFrameTimestampNs,
            frameTimestampNs,
            rawTriples.Count,
            sampleRateHz);

        var samples = new List<AccSample>(rawTriples.Count);
        for (var i = 0; i < rawTriples.Count; i++)
        {
            var sensorTs = timestampsNs[i];
            var deltaFromLastNs = frameTimestampNs >= sensorTs ? frameTimestampNs - sensorTs : 0UL;
            var phoneTs = deltaFromLastNs == 0UL
                ? packetArrivalLocal
                : packetArrivalLocal - TimeSpan.FromTicks((long)Math.Round(deltaFromLastNs / 100.0));

            var (x, y, z) = rawTriples[i];
            samples.Add(new AccSample(phoneTs, sensorTs, x, y, z));
        }

        return new AccDataPacket(frameTimestampNs, frameTypeByte, isCompressed, samples);
    }

    /// <summary>
    /// Computes per-sample sensor timestamps in nanoseconds using Polar SDK's backward interpolation rule:
    /// the header timestamp belongs to the final sample in the frame.
    /// </summary>
    public static ulong[] InterpolateSensorTimestampsNs(
        ulong previousFrameTimestampNs,
        ulong frameTimestampNs,
        int sampleCount,
        int sampleRateHz)
    {
        if (sampleCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleCount), "Sample count must be positive.");

        if (sampleCount == 1)
            return [frameTimestampNs];

        var effectiveRate = sampleRateHz > 0 ? sampleRateHz : 25;
        var expectedStepNs = 1_000_000_000.0 / effectiveRate;

        // Use inter-frame spacing when previousFrameTimestampNs is valid and monotonic within a sane window.
        // Fall back to configured sampleRateHz on the first packet or after a large gap/clock jump.
        var usePreviousFrame = previousFrameTimestampNs > 0UL && frameTimestampNs > previousFrameTimestampNs;
        double stepNs;
        double startNs;

        if (usePreviousFrame)
        {
            var deltaNs = (double)(frameTimestampNs - previousFrameTimestampNs);
            var estimatedStep = deltaNs / sampleCount;

            // Sanity bound: if gap is > 5x expected step, treat as discontinuity and use nominal sample rate
            if (estimatedStep > 0.0 && estimatedStep <= expectedStepNs * 5.0)
            {
                stepNs = estimatedStep;
                startNs = previousFrameTimestampNs + stepNs;
            }
            else
            {
                stepNs = expectedStepNs;
                startNs = Math.Max(0.0, frameTimestampNs - (stepNs * (sampleCount - 1)));
            }
        }
        else
        {
            stepNs = expectedStepNs;
            startNs = Math.Max(0.0, frameTimestampNs - (stepNs * (sampleCount - 1)));
        }

        var result = new ulong[sampleCount];
        for (var i = 0; i < sampleCount - 1; i++)
        {
            var ts = Math.Round(startNs + (stepNs * i));
            result[i] = ts > 0.0 ? (ulong)ts : 0UL;
        }

        result[sampleCount - 1] = frameTimestampNs;
        return result;
    }

    private static List<(int X, int Y, int Z)> DecodeRawAcc(ReadOnlySpan<byte> payload, int bytesPerAxis, float factor)
    {
        var bytesPerSample = bytesPerAxis * AccChannels;
        if (payload.Length % bytesPerSample != 0)
            throw new FormatException($"Raw PMD ACC payload length {payload.Length} is not a multiple of {bytesPerSample}.");

        var sampleCount = payload.Length / bytesPerSample;
        var samples = new List<(int X, int Y, int Z)>(sampleCount);
        var applyFactor = Math.Abs(factor - 1.0f) > 1e-6f;

        var offset = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var x = ReadSignedLittleEndian(payload.Slice(offset, bytesPerAxis));
            offset += bytesPerAxis;
            var y = ReadSignedLittleEndian(payload.Slice(offset, bytesPerAxis));
            offset += bytesPerAxis;
            var z = ReadSignedLittleEndian(payload.Slice(offset, bytesPerAxis));
            offset += bytesPerAxis;

            if (applyFactor)
            {
                x = (int)Math.Round(x * factor);
                y = (int)Math.Round(y * factor);
                z = (int)Math.Round(z * factor);
            }

            samples.Add((x, y, z));
        }

        return samples;
    }

    private static List<(int X, int Y, int Z)> DecodeCompressedAcc(ReadOnlySpan<byte> payload, float scaleFactor)
    {
        const int refSampleBytes = AccChannels * 2; // 3 x int16 LE
        if (payload.Length < refSampleBytes)
            throw new FormatException($"Compressed PMD ACC payload too short for reference sample: {payload.Length} bytes.");

        var curX = (int)BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(0, 2));
        var curY = (int)BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(2, 2));
        var curZ = (int)BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(4, 2));

        var rawSamples = new List<(int X, int Y, int Z)> { (curX, curY, curZ) };
        var offset = refSampleBytes;

        while (offset < payload.Length)
        {
            if (offset + 2 > payload.Length)
                throw new FormatException($"Truncated delta frame header at offset {offset} (length {payload.Length}).");

            var deltaSizeBits = payload[offset++];
            var sampleCount = payload[offset++];

            if (sampleCount == 0)
                continue;

            if (deltaSizeBits == 0)
            {
                // Zero-width deltas mean repeated identical values
                for (var s = 0; s < sampleCount; s++)
                    rawSamples.Add((curX, curY, curZ));
                continue;
            }

            if (deltaSizeBits > 32)
                throw new FormatException($"Invalid delta bit width: {deltaSizeBits}.");

            var totalBits = sampleCount * deltaSizeBits * AccChannels;
            var byteLength = (totalBits + 7) / 8;

            if (offset + byteLength > payload.Length)
                throw new FormatException(
                    $"Truncated delta frame payload at offset {offset}: needed {byteLength} bytes, remaining {payload.Length - offset}.");

            var deltaBytes = payload.Slice(offset, byteLength);
            var bitOffset = 0;

            for (var s = 0; s < sampleCount; s++)
            {
                var dx = ReadSignedBitsLsbFirst(deltaBytes, bitOffset, deltaSizeBits);
                bitOffset += deltaSizeBits;
                var dy = ReadSignedBitsLsbFirst(deltaBytes, bitOffset, deltaSizeBits);
                bitOffset += deltaSizeBits;
                var dz = ReadSignedBitsLsbFirst(deltaBytes, bitOffset, deltaSizeBits);
                bitOffset += deltaSizeBits;

                curX += dx;
                curY += dy;
                curZ += dz;
                rawSamples.Add((curX, curY, curZ));
            }

            offset += byteLength;
        }

        if (Math.Abs(scaleFactor - 1.0f) <= 1e-6f)
            return rawSamples;

        var scaled = new List<(int X, int Y, int Z)>(rawSamples.Count);
        foreach (var (x, y, z) in rawSamples)
        {
            scaled.Add((
                (int)(x * scaleFactor),
                (int)(y * scaleFactor),
                (int)(z * scaleFactor)));
        }

        return scaled;
    }

    /// <summary>
    /// Reads a two's-complement signed integer of <paramref name="bitWidth"/> bits packed LSB-first.
    /// Matches Polar BLE SDK's BlePMDClient.parseDeltaFrame bit ordering.
    /// </summary>
    internal static int ReadSignedBitsLsbFirst(ReadOnlySpan<byte> bytes, int bitOffset, int bitWidth)
    {
        uint value = 0;
        for (var i = 0; i < bitWidth; i++)
        {
            var absBit = bitOffset + i;
            var byteIdx = absBit >> 3;
            var bitInByte = absBit & 7;
            if ((bytes[byteIdx] & (1 << bitInByte)) != 0)
                value |= 1U << i;
        }

        if (bitWidth < 32)
        {
            var signBit = 1U << (bitWidth - 1);
            if ((value & signBit) != 0)
            {
                var signExtendMask = ~((1U << bitWidth) - 1U);
                value |= signExtendMask;
            }
        }

        return unchecked((int)value);
    }

    private static int ReadSignedLittleEndian(ReadOnlySpan<byte> bytes) =>
        bytes.Length switch
        {
            1 => (sbyte)bytes[0],
            2 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
            3 => SignExtend24(bytes[0] | (bytes[1] << 8) | (bytes[2] << 16)),
            4 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
            _ => throw new ArgumentOutOfRangeException(nameof(bytes)),
        };

    private static int SignExtend24(int value) => (value & 0x0080_0000) != 0 ? value | unchecked((int)0xFF00_0000) : value;

    private static int ReadLittleEndianInt(ReadOnlySpan<byte> bytes) =>
        bytes.Length switch
        {
            1 => bytes[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            4 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
            _ => 0,
        };

    private static int GetSettingFieldSize(byte typeId) =>
        typeId switch
        {
            (byte)PmdSettingType.SampleRate => 2,
            (byte)PmdSettingType.Resolution => 2,
            (byte)PmdSettingType.Range => 2,
            (byte)PmdSettingType.RangeMilliunit => 4,
            (byte)PmdSettingType.Channels => 1,
            (byte)PmdSettingType.Factor => 4,
            (byte)PmdSettingType.Security => 16,
            7 => 1,  // DERIVED_MEASUREMENT_METHOD
            8 => 1,  // SOURCE_MEASUREMENT_TYPE
            9 => 2,  // SOURCE_MEASUREMENT_SAMPLE_RATE
            10 => 4, // SOURCE_MEASUREMENT_RANGE
            11 => 4, // DERIVED_MEASUREMENT_TIME_WINDOW
            12 => 1, // DERIVED_MEASUREMENT_SETTINGS_GROUP_ID
            _ => -1,
        };

    private static int ChooseSampleRate(IReadOnlyList<int> supported, int preferred)
    {
        if (supported.Count == 0)
            return preferred > 0 ? preferred : 25;

        if (supported.Contains(preferred))
            return preferred;

        // Fall back to closest supported rate
        return supported.OrderBy(r => Math.Abs(r - preferred)).First();
    }

    private static int ChooseResolution(IReadOnlyList<int> supported, int preferred)
    {
        if (supported.Count == 0)
            return preferred > 0 ? preferred : 16;

        if (supported.Contains(preferred))
            return preferred;

        return supported.OrderBy(r => Math.Abs(r - preferred)).First();
    }

    private static int ChooseRange(IReadOnlyList<int> supported, int preferred)
    {
        if (supported.Count == 0)
            return preferred > 0 ? preferred : 8;

        if (supported.Contains(preferred))
            return preferred;

        // Prefer 8G, then 2G, then 4G per spec
        int[] fallbackOrder = [8, 2, 4, 16];
        foreach (var candidate in fallbackOrder)
        {
            if (supported.Contains(candidate))
                return candidate;
        }

        return supported[0];
    }
}

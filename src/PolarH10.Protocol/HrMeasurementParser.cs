using System.Buffers.Binary;
using PolarH10.Protocol.Models;

namespace PolarH10.Protocol;

/// <summary>
/// Parses standard Bluetooth LE Heart Rate Measurement (0x2A37) packets,
/// including uint8/uint16 heart rate, sensor contact flags, energy expended,
/// and multiple 1/1024-second R-R intervals with back-calculated sub-packet timestamps.
/// </summary>
public static class HrMeasurementParser
{
    private const byte FlagHeartRate16Bit = 0x01;
    private const byte FlagSensorContactDetected = 0x02;
    private const byte FlagSensorContactSupported = 0x04;
    private const byte FlagEnergyExpendedPresent = 0x08;
    private const byte FlagRrIntervalPresent = 0x10;

    /// <summary>
    /// Parses a BLE 0x2A37 characteristic payload.
    /// </summary>
    /// <param name="payload">Raw notification bytes from 0x2A37.</param>
    /// <param name="packetArrivalLocal">Local wall-clock timestamp when the notification arrived.</param>
    public static HrMeasurementPacket Parse(ReadOnlySpan<byte> payload, DateTime packetArrivalLocal)
    {
        if (payload.Length < 2)
            throw new FormatException($"HR Measurement (0x2A37) payload too short: {payload.Length} bytes.");

        var flags = payload[0];
        var offset = 1;

        var isHr16Bit = (flags & FlagHeartRate16Bit) != 0;
        int hrBpm;
        if (isHr16Bit)
        {
            if (payload.Length < offset + 2)
                throw new FormatException($"HR Measurement (0x2A37) truncated reading 16-bit HR: {payload.Length} bytes.");
            hrBpm = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            offset += 2;
        }
        else
        {
            hrBpm = payload[offset];
            offset += 1;
        }

        bool? sensorContact = (flags & FlagSensorContactSupported) != 0
            ? (flags & FlagSensorContactDetected) != 0
            : null;

        int? energyExpended = null;
        if ((flags & FlagEnergyExpendedPresent) != 0)
        {
            if (payload.Length < offset + 2)
                throw new FormatException($"HR Measurement (0x2A37) truncated reading Energy Expended: {payload.Length} bytes.");
            energyExpended = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
            offset += 2;
        }

        var rrSamples = new List<RrSample>();
        if ((flags & FlagRrIntervalPresent) != 0 && offset + 2 <= payload.Length)
        {
            var rrCount = (payload.Length - offset) / 2;
            var rawTicks = new ushort[rrCount];
            var exactMs = new double[rrCount];

            for (var i = 0; i < rrCount; i++)
            {
                var ticks = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset + (i * 2), 2));
                rawTicks[i] = ticks;
                exactMs[i] = ticks * (1000.0 / 1024.0);
            }

            // Back-calculate sub-packet timestamps from arrival time:
            // The final RR beat in the packet is anchored at packetArrivalLocal, and each preceding
            // beat is shifted backward by the exact cumulative duration of the subsequent intervals.
            var remainingMs = new double[rrCount];
            double accum = 0.0;
            for (var i = rrCount - 2; i >= 0; i--)
            {
                accum += exactMs[i + 1];
                remainingMs[i] = accum;
            }

            for (var i = 0; i < rrCount; i++)
            {
                var beatTime = remainingMs[i] > 0.0
                    ? packetArrivalLocal - TimeSpan.FromMilliseconds(remainingMs[i])
                    : packetArrivalLocal;
                var roundedMs = (int)Math.Round(exactMs[i], MidpointRounding.AwayFromZero);
                rrSamples.Add(new RrSample(beatTime, roundedMs, exactMs[i], rawTicks[i]));
            }
        }

        var hrSample = new HrSample(packetArrivalLocal, hrBpm, sensorContact, energyExpended);
        return new HrMeasurementPacket(hrSample, rrSamples);
    }

    public static bool TryParse(ReadOnlySpan<byte> payload, DateTime packetArrivalLocal, out HrMeasurementPacket? packet)
    {
        try
        {
            packet = Parse(payload, packetArrivalLocal);
            return true;
        }
        catch
        {
            packet = null;
            return false;
        }
    }
}

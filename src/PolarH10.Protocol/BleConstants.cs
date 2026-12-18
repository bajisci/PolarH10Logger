using System.Text.RegularExpressions;

namespace PolarH10.Protocol;

/// <summary>
/// Standard BLE GATT and Polar Measurement Data (PMD) UUIDs, opcodes, and protocol constants.
/// </summary>
public static partial class BleConstants
{
    // Standard Heart Rate Service (HRS)
    public static readonly Guid HeartRateServiceUuid = Guid.Parse("0000180d-0000-1000-8000-00805f9b34fb");
    public static readonly Guid HeartRateMeasurementUuid = Guid.Parse("00002a37-0000-1000-8000-00805f9b34fb");

    // Standard Battery Service (BAS)
    public static readonly Guid BatteryServiceUuid = Guid.Parse("0000180f-0000-1000-8000-00805f9b34fb");
    public static readonly Guid BatteryLevelUuid = Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb");

    // Standard Client Characteristic Configuration Descriptor (CCCD)
    public static readonly Guid ClientCharacteristicConfigUuid = Guid.Parse("00002902-0000-1000-8000-00805f9b34fb");

    // Polar Measurement Data (PMD) Service
    public static readonly Guid PmdServiceUuid = Guid.Parse("fb005c80-02e7-f387-1cad-8acd2d8df0c8");
    public static readonly Guid PmdControlPointUuid = Guid.Parse("fb005c81-02e7-f387-1cad-8acd2d8df0c8");
    public static readonly Guid PmdDataUuid = Guid.Parse("fb005c82-02e7-f387-1cad-8acd2d8df0c8");

    // CCCD payload values
    public static readonly byte[] EnableNotificationValue = [0x01, 0x00];
    public static readonly byte[] EnableIndicationValue = [0x02, 0x00];
    public static readonly byte[] DisableNotificationValue = [0x00, 0x00];

    // BLE connection & PMD constants
    public const int DesiredMtu = 247;
    public const byte PmdControlPointResponseHeader = 0xF0;
    public const byte PmdDeltaFrameBitMask = 0x80;
    public const byte PmdFrameTypeBitMask = 0x7F;
    public const int LowBatteryWarningThresholdPercent = 20;

    /// <summary>
    /// Polar H10 sensor timestamp epoch: 2000-01-01T00:00:00Z.
    /// </summary>
    public static readonly DateTime PolarEpochUtc = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [GeneratedRegex(@"Polar\s+H10\s+([A-Fa-f0-9]{6,12})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PolarH10NameRegex();

    [GeneratedRegex(@"[^A-Za-z0-9]", RegexOptions.Compiled)]
    private static partial Regex NonAlphanumericRegex();

    /// <summary>
    /// Extracts the 8-character Polar H10 device ID from a BLE advertising name (e.g. "Polar H10 12345678" -> "12345678").
    /// Falls back to a sanitized MAC address suffix if the device name does not contain an ID.
    /// </summary>
    public static string ExtractDeviceId(string? deviceName, string? macAddress = null)
    {
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var match = PolarH10NameRegex().Match(deviceName.Trim());
            if (match.Success)
                return match.Groups[1].Value.ToUpperInvariant();

            var tokens = deviceName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length > 0)
            {
                var last = NonAlphanumericRegex().Replace(tokens[^1], string.Empty);
                if (last.Length >= 4)
                    return last.ToUpperInvariant();
            }
        }

        if (!string.IsNullOrWhiteSpace(macAddress))
        {
            var cleanMac = NonAlphanumericRegex().Replace(macAddress, string.Empty).ToUpperInvariant();
            if (cleanMac.Length >= 8)
                return cleanMac[^8..];
            if (cleanMac.Length > 0)
                return cleanMac;
        }

        return "UNKNOWN";
    }
}

public enum PmdOpCode : byte
{
    Null = 0x00,
    GetMeasurementSettings = 0x01,
    RequestMeasurementStart = 0x02,
    StopMeasurement = 0x03,
    GetSdkModeMeasurementSettings = 0x04,
    GetMeasurementStatus = 0x05,
    GetSdkModeStatus = 0x06,
}

public enum PmdMeasurementType : byte
{
    Ecg = 0x00,
    Ppg = 0x01,
    Acc = 0x02,
    Ppi = 0x03,
    Gyro = 0x05,
    Magnetometer = 0x06,
    SdkMode = 0x09,
    Location = 0x0A,
    Pressure = 0x0B,
    Temperature = 0x0C,
}

public enum PmdSettingType : byte
{
    SampleRate = 0x00,
    Resolution = 0x01,
    Range = 0x02,
    RangeMilliunit = 0x03,
    Channels = 0x04,
    Factor = 0x05,
    Security = 0x06,
}

public enum PmdResponseStatus : int
{
    Success = 0,
    InvalidOpCode = 1,
    InvalidMeasurementType = 2,
    NotSupported = 3,
    InvalidLength = 4,
    InvalidParameter = 5,
    AlreadyInState = 6,
    InvalidResolution = 7,
    InvalidSampleRate = 8,
    InvalidRange = 9,
    InvalidMtu = 10,
    InvalidNumberOfChannels = 11,
    InvalidState = 12,
    DeviceInCharger = 13,
    DiskFull = 14,
    UnknownError = -1,
}

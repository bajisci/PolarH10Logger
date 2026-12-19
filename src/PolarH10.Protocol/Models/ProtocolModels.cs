namespace PolarH10.Protocol.Models;

/// <summary>
/// Parsed Heart Rate sample from standard BLE 0x2A37 characteristic.
/// </summary>
public sealed record HrSample(
    DateTime PhoneTimestampLocal,
    int HeartRateBpm,
    bool? SensorContactDetected,
    int? EnergyExpendedKj);

/// <summary>
/// Parsed R-R interval sample from standard BLE 0x2A37 characteristic.
/// </summary>
public sealed record RrSample(
    DateTime PhoneTimestampLocal,
    int IntervalMs,
    double ExactIntervalMs,
    ushort RawTicks1024);

/// <summary>
/// Complete parsed BLE 0x2A37 notification packet.
/// </summary>
public sealed record HrMeasurementPacket(
    HrSample HeartRate,
    IReadOnlyList<RrSample> RrSamples);

/// <summary>
/// Parsed 3-axis accelerometer sample from Polar PMD ACC data packet.
/// Axes are logged raw and unmodified in milli-g (mg).
/// </summary>
public sealed record AccSample(
    DateTime PhoneTimestampLocal,
    ulong SensorTimestampNs,
    int X,
    int Y,
    int Z);

/// <summary>
/// Parsed PMD ACC packet result including samples and the frame's anchor timestamp.
/// </summary>
public sealed record AccDataPacket(
    ulong FrameTimestampNs,
    byte FrameTypeByte,
    bool IsCompressed,
    IReadOnlyList<AccSample> Samples);

/// <summary>
/// Selected PMD ACC stream configuration.
/// </summary>
public sealed record PmdAccSettings(
    int SampleRateHz,
    int ResolutionBits,
    int RangeG,
    int? Channels = null,
    float Factor = 1.0f);

/// <summary>
/// Firmware-supported PMD ACC settings returned by GetMeasurementSettings (0x01, 0x02).
/// </summary>
public sealed record PmdAvailableSettings(
    IReadOnlyList<int> SampleRates,
    IReadOnlyList<int> Resolutions,
    IReadOnlyList<int> Ranges,
    IReadOnlyList<int> Channels)
{
    public static PmdAvailableSettings Empty { get; } = new([], [], [], []);
}

/// <summary>
/// Parsed indication from PMD Control Point (0xFB005C81).
/// </summary>
public sealed record PmdControlResponse(
    byte ResponseCode,
    PmdOpCode OpCode,
    PmdMeasurementType MeasurementType,
    PmdResponseStatus Status,
    bool HasMore,
    byte[] Parameters)
{
    public bool IsSuccess => Status == PmdResponseStatus.Success;
    public bool IsAlreadyInState => Status == PmdResponseStatus.AlreadyInState;
}

/// <summary>
/// User-selected recording session configuration.
/// </summary>
public sealed record RecordingConfig(
    string DeviceAddress,
    string DeviceName,
    string DeviceId,
    bool LogRr = true,
    bool LogAcc = true,
    bool LogHr = false,
    int AccSampleRateHz = 25,
    int AccRangeG = 8,
    double SegmentRotationGapSeconds = 5.0,
    int FlushIntervalSeconds = 5,
    string? OutputTreeUri = null)
{
    /// <summary>
    /// BLE 0x2A37 must be subscribed whenever either RR or HR logging is enabled.
    /// </summary>
    public bool RequiresHrCharacteristic => LogRr || LogHr;
}

public enum PolarConnectionState
{
    Idle = 0,
    Connecting = 1,
    Configuring = 2,
    Recording = 3,
    Reconnecting = 4,
    Stopping = 5,
    Error = 6,
}

public enum DataHealthStatus
{
    Idle = 0,
    Healthy = 1,
    Stalled = 2,
    Disconnected = 3,
}

/// <summary>
/// Current active output segment filenames and written byte counts.
/// </summary>
public sealed record ActiveSegmentInfo(
    int SegmentIndex,
    string? RrFileName,
    long RrBytes,
    string? AccFileName,
    long AccBytes,
    string? HrFileName,
    long HrBytes)
{
    public static ActiveSegmentInfo Empty { get; } = new(0, null, 0, null, 0, null, 0);
}

/// <summary>
/// Immutable telemetry snapshot pushed to UI and Android ForegroundService notification.
/// </summary>
public sealed record TelemetrySnapshot(
    PolarConnectionState ConnectionState,
    string StatusMessage,
    string? DeviceName,
    string? DeviceId,
    string? DeviceAddress,
    int? HeartRateBpm,
    int? LastRrMs,
    double? HrvRmssdMs,
    int? LastAccX,
    int? LastAccY,
    int? LastAccZ,
    double MeasuredAccHz,
    int ConfiguredAccHz,
    int? BatteryPercent,
    int? RssiDbm,
    DateTime? StartedAtUtc,
    DateTime? LastRrPacketUtc,
    DateTime? LastAccPacketUtc,
    long RrSampleCount,
    long AccSampleCount,
    int ReconnectCount,
    int WatchdogTriggerCount,
    ActiveSegmentInfo SegmentInfo,
    DataHealthStatus DataHealth)
{
    public bool IsBatteryLow => BatteryPercent is <= BleConstants.LowBatteryWarningThresholdPercent;

    public static TelemetrySnapshot Idle { get; } = new(
        PolarConnectionState.Idle,
        "Idle",
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        0.0,
        25,
        null,
        null,
        null,
        null,
        null,
        0,
        0,
        0,
        0,
        ActiveSegmentInfo.Empty,
        DataHealthStatus.Idle);
}

/// <summary>
/// Discovered Polar H10 BLE device during scanning.
/// </summary>
public sealed record DiscoveredPolarDevice(
    string Address,
    string Name,
    string DeviceId,
    int RssiDbm,
    DateTime LastSeenUtc);

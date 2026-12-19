using System.Globalization;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using PolarH10.Protocol.Models;

namespace PolarH10.Android.Ble;

/// <summary>
/// Android ForegroundService (connectedDevice) with PARTIAL_WAKE_LOCK for rock-solid
/// 8+ hour overnight Polar H10 recording. Keeps live recording running even with the screen off
/// and updates the persistent silent notification with live HR, ACC rate, elapsed time, or reconnect status.
/// </summary>
[Service(
    Name = "com.polarh10logger.ble.PolarRecordingService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class PolarRecordingService : Service
{
    public const string ActionStart = "com.polarh10logger.action.START";
    public const string ActionStop = "com.polarh10logger.action.STOP";

    public const string ExtraDeviceAddress = "device_address";
    public const string ExtraDeviceName = "device_name";
    public const string ExtraDeviceId = "device_id";
    public const string ExtraLogRr = "log_rr";
    public const string ExtraLogAcc = "log_acc";
    public const string ExtraLogHr = "log_hr";
    public const string ExtraAccRateHz = "acc_rate_hz";
    public const string ExtraAccRangeG = "acc_range_g";
    public const string ExtraOutputTreeUri = "output_tree_uri";

    private const string NotificationChannelId = "polar_h10_recording_channel";
    private const int NotificationId = 1010;

    private static readonly object StaticSync = new();
    private static TelemetrySnapshot _latestSnapshot = TelemetrySnapshot.Idle;
    private static readonly List<string> RecentLogs = [];

    private PolarConnectionManager? _manager;
    private PowerManager.WakeLock? _wakeLock;
    private DateTime _lastNotificationUpdateUtc = DateTime.MinValue;

    public static TelemetrySnapshot CurrentSnapshot
    {
        get { lock (StaticSync) return _latestSnapshot; }
    }

    public static IReadOnlyList<string> GetRecentLogs()
    {
        lock (StaticSync) return [.. RecentLogs];
    }

    public static bool IsRecordingActive =>
        CurrentSnapshot.ConnectionState is not PolarConnectionState.Idle;

    public static event Action<TelemetrySnapshot>? SnapshotChanged;
    public static event Action<string>? LogEntryAdded;

    /// <summary>
    /// Starts the ForegroundService with the specified Polar H10 recording configuration.
    /// </summary>
    public static void StartRecording(Context context, RecordingConfig config)
    {
        var intent = new Intent(context, typeof(PolarRecordingService));
        intent.SetAction(ActionStart);
        intent.PutExtra(ExtraDeviceAddress, config.DeviceAddress);
        intent.PutExtra(ExtraDeviceName, config.DeviceName);
        intent.PutExtra(ExtraDeviceId, config.DeviceId);
        intent.PutExtra(ExtraLogRr, config.LogRr);
        intent.PutExtra(ExtraLogAcc, config.LogAcc);
        intent.PutExtra(ExtraLogHr, config.LogHr);
        intent.PutExtra(ExtraAccRateHz, config.AccSampleRateHz);
        intent.PutExtra(ExtraAccRangeG, config.AccRangeG);
        if (!string.IsNullOrWhiteSpace(config.OutputTreeUri))
            intent.PutExtra(ExtraOutputTreeUri, config.OutputTreeUri);

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
    }

    /// <summary>
    /// Requests a graceful stop of the active recording (sends Stop ACC, flushes files, releases wake lock).
    /// </summary>
    public static void StopRecording(Context context)
    {
        var intent = new Intent(context, typeof(PolarRecordingService));
        intent.SetAction(ActionStop);
        context.StartService(intent);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        EnsureNotificationChannel();
        _manager = new PolarConnectionManager(this);
        _manager.TelemetryUpdated += OnTelemetryUpdated;
        _manager.DiagnosticEntryLogged += OnDiagnosticLogEntry;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var action = intent?.Action;

        if (action == ActionStop)
        {
            _ = StopGracefullyAndShutdownAsync();
            return StartCommandResult.NotSticky;
        }

        if (action == ActionStart && intent is not null)
        {
            var address = intent.GetStringExtra(ExtraDeviceAddress);
            var name = intent.GetStringExtra(ExtraDeviceName) ?? "Polar H10";
            var deviceId = intent.GetStringExtra(ExtraDeviceId) ?? "UNKNOWN";
            var logRr = intent.GetBooleanExtra(ExtraLogRr, true);
            var logAcc = intent.GetBooleanExtra(ExtraLogAcc, true);
            var logHr = intent.GetBooleanExtra(ExtraLogHr, false);
            var accRate = intent.GetIntExtra(ExtraAccRateHz, 25);
            var accRange = intent.GetIntExtra(ExtraAccRangeG, 8);
            var outputTreeUri = intent.GetStringExtra(ExtraOutputTreeUri);

            if (string.IsNullOrWhiteSpace(address))
            {
                StopSelf();
                return StartCommandResult.NotSticky;
            }

            var config = new RecordingConfig(address, name, deviceId, logRr, logAcc, logHr, accRate, accRange, OutputTreeUri: outputTreeUri);

            AcquireWakeLock();
            PromoteToForeground($"Connecting to {name}...");
            _manager?.Start(config);

            return StartCommandResult.RedeliverIntent;
        }

        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        ReleaseWakeLock();
        _manager?.Dispose();
        _manager = null;
        base.OnDestroy();
    }

    private async Task StopGracefullyAndShutdownAsync()
    {
        try
        {
            if (_manager is not null)
                await _manager.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            ReleaseWakeLock();
            if (OperatingSystem.IsAndroidVersionAtLeast(24))
                StopForeground(StopForegroundFlags.Remove);
            else
            {
#pragma warning disable CA1422
                StopForeground(true);
#pragma warning restore CA1422
            }
            StopSelf();
        }
    }

    private void OnTelemetryUpdated(TelemetrySnapshot snapshot)
    {
        lock (StaticSync) _latestSnapshot = snapshot;
        SnapshotChanged?.Invoke(snapshot);

        var now = DateTime.UtcNow;
        if ((now - _lastNotificationUpdateUtc) >= TimeSpan.FromSeconds(2) ||
            snapshot.ConnectionState is PolarConnectionState.Reconnecting or PolarConnectionState.Connecting or PolarConnectionState.Stopping)
        {
            _lastNotificationUpdateUtc = now;
            UpdateNotification(FormatNotificationText(snapshot));
        }
    }

    private void OnDiagnosticLogEntry(string line)
    {
        lock (StaticSync)
        {
            RecentLogs.Add(line);
            if (RecentLogs.Count > 100)
                RecentLogs.RemoveAt(0);
        }

        LogEntryAdded?.Invoke(line);
    }

    private void PromoteToForeground(string contentText)
    {
        var notification = BuildNotification(contentText);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, ForegroundService.TypeConnectedDevice);
        else
            StartForeground(NotificationId, notification);
    }

    private void UpdateNotification(string contentText)
    {
        try
        {
            var nm = GetSystemService(NotificationService) as NotificationManager;
            nm?.Notify(NotificationId, BuildNotification(contentText));
        }
        catch
        {
            // Ignore transient notification update errors.
        }
    }

    private Notification BuildNotification(string contentText)
    {
        var launchIntent = PackageManager?.GetLaunchIntentForPackage(PackageName ?? string.Empty);
        PendingIntent? contentPendingIntent = null;
        if (launchIntent is not null)
        {
            launchIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            contentPendingIntent = PendingIntent.GetActivity(
                this,
                0,
                launchIntent,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        }

        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, NotificationChannelId)
            : CreateLegacyBuilder();

        builder
            .SetContentTitle("Polar H10 Logger")
            .SetContentText(contentText)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDataBluetooth)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true);

        if (contentPendingIntent is not null)
            builder.SetContentIntent(contentPendingIntent);

        return builder.Build();
    }

#pragma warning disable CA1422
    private Notification.Builder CreateLegacyBuilder() => new(this);
#pragma warning restore CA1422

    private void EnsureNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;

        var nm = GetSystemService(NotificationService) as NotificationManager;
        if (nm is null || nm.GetNotificationChannel(NotificationChannelId) is not null)
            return;

        using var channel = new NotificationChannel(
            NotificationChannelId,
            "Polar H10 Recording",
            NotificationImportance.Low)
        {
            Description = "Ongoing status of Polar H10 overnight BLE recording.",
        };
        channel.SetShowBadge(false);
        nm.CreateNotificationChannel(channel);
    }

    private void AcquireWakeLock()
    {
        if (_wakeLock is not null && _wakeLock.IsHeld)
            return;

        var pm = GetSystemService(PowerService) as PowerManager;
        _wakeLock = pm?.NewWakeLock(WakeLockFlags.Partial, "PolarH10Logger::RecordingWakeLock");
        _wakeLock?.SetReferenceCounted(false);
        _wakeLock?.Acquire();
    }

    private void ReleaseWakeLock()
    {
        if (_wakeLock is null)
            return;

        try
        {
            if (_wakeLock.IsHeld)
                _wakeLock.Release();
        }
        catch { }
        finally
        {
            _wakeLock.Dispose();
            _wakeLock = null;
        }
    }

    public static string FormatNotificationText(TelemetrySnapshot s)
    {
        if (s.ConnectionState == PolarConnectionState.Reconnecting)
            return s.StatusMessage;

        if (s.ConnectionState is PolarConnectionState.Connecting or PolarConnectionState.Configuring or PolarConnectionState.Stopping)
            return s.StatusMessage;

        var elapsed = s.StartedAtUtc.HasValue
            ? (DateTime.UtcNow - s.StartedAtUtc.Value)
            : TimeSpan.Zero;
        var elapsedStr = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";

        var hrPart = s.HeartRateBpm.HasValue ? $"{s.HeartRateBpm.Value} bpm" : "-- bpm";
        var accPart = s.MeasuredAccHz > 0.5
            ? $"{Math.Round(s.MeasuredAccHz).ToString(CultureInfo.InvariantCulture)} Hz ACC"
            : $"{s.ConfiguredAccHz} Hz ACC";

        var prefix = s.DataHealth == DataHealthStatus.Stalled ? "Stalled" : "Recording";
        var batteryWarn = s.IsBatteryLow ? $" · LOW BAT {s.BatteryPercent}%" : string.Empty;

        return $"{prefix} · {hrPart} · {accPart} · {elapsedStr}{batteryWarn}";
    }
}

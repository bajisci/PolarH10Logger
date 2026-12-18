using System.Globalization;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using PolarH10.Android.Ble;
using PolarH10.Protocol;
using PolarH10.Protocol.Models;

namespace PolarH10Logger.Android;

[Activity(
    Label = "Polar H10 Logger",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity
{
    private const int PermissionRequestCode = 4001;
    private const string PrefsName = "polar_h10_logger_prefs";
    private const string PrefDeviceAddress = "last_device_address";
    private const string PrefDeviceName = "last_device_name";
    private const string PrefDeviceId = "last_device_id";
    private const string PrefLogRr = "log_rr";
    private const string PrefLogAcc = "log_acc";
    private const string PrefLogHr = "log_hr";
    private const string PrefAccRateHz = "acc_rate_hz";

    private static readonly int[] AccRateOptions = [25, 50, 100, 200];

    private PolarBleScanner? _scanner;

    // UI references
    private LinearLayout _cardPermissions = null!;
    private TextView _txtPermissionsStatus = null!;
    private Button _btnGrantPermissions = null!;
    private Button _btnBatteryOptimization = null!;
    private Button _btnStartStop = null!;

    private View _viewHeartbeatDot = null!;
    private TextView _txtConnectionStatus = null!;
    private TextView _txtElapsed = null!;
    private TextView _txtDataHealthHint = null!;
    private TextView _txtHrValue = null!;
    private TextView _txtRrValue = null!;
    private TextView _txtHrvValue = null!;
    private TextView _txtAccRate = null!;
    private TextView _txtAccXyz = null!;
    private TextView _txtBattery = null!;
    private TextView _txtRssi = null!;
    private TextView _txtReconnects = null!;
    private TextView _txtSampleCounts = null!;
    private TextView _txtOutputFiles = null!;

    private Button _btnScan = null!;
    private TextView _txtSelectedDevice = null!;
    private LinearLayout _layoutScannedDevices = null!;

    private CheckBox _chkLogRr = null!;
    private CheckBox _chkLogAcc = null!;
    private CheckBox _chkLogHr = null!;
    private Spinner _spnAccRate = null!;
    private TextView _txtDiagnosticLog = null!;

    private string? _selectedAddress;
    private string? _selectedName;
    private string? _selectedDeviceId;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);

        BindViews();
        SetupAccRateSpinner();
        LoadSavedPreferences();

        _scanner = new PolarBleScanner(this);
        _scanner.DevicesUpdated += OnScannedDevicesUpdated;
        _scanner.ScanFailed += OnScanFailed;

        _btnGrantPermissions.Click += (_, _) => RequestMissingPermissions();
        _btnBatteryOptimization.Click += (_, _) => OpenBatteryOptimizationPrompt();
        _btnScan.Click += (_, _) => ToggleScan();
        _btnStartStop.Click += (_, _) => OnStartStopClicked();

        _chkLogRr.CheckedChange += (_, _) => SaveStreamPreferences();
        _chkLogAcc.CheckedChange += (_, _) => SaveStreamPreferences();
        _chkLogHr.CheckedChange += (_, _) => SaveStreamPreferences();
        _spnAccRate.ItemSelected += (_, _) => SaveStreamPreferences();

        RefreshPermissionsCard();
        RenderTelemetry(PolarRecordingService.CurrentSnapshot);
        RenderDiagnosticLogs();
    }

    protected override void OnStart()
    {
        base.OnStart();
        PolarRecordingService.SnapshotChanged += OnServiceSnapshotChanged;
        PolarRecordingService.LogEntryAdded += OnServiceLogEntryAdded;
        RefreshPermissionsCard();
        RenderTelemetry(PolarRecordingService.CurrentSnapshot);
        RenderDiagnosticLogs();
    }

    protected override void OnResume()
    {
        base.OnResume();
        RefreshPermissionsCard();
    }

    protected override void OnStop()
    {
        PolarRecordingService.SnapshotChanged -= OnServiceSnapshotChanged;
        PolarRecordingService.LogEntryAdded -= OnServiceLogEntryAdded;
        StopScanIfRunning();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        _scanner?.Dispose();
        _scanner = null;
        base.OnDestroy();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PermissionRequestCode)
        {
            RefreshPermissionsCard();
        }
    }

    private void BindViews()
    {
        _cardPermissions = FindViewById<LinearLayout>(Resource.Id.cardPermissions)!;
        _txtPermissionsStatus = FindViewById<TextView>(Resource.Id.txtPermissionsStatus)!;
        _btnGrantPermissions = FindViewById<Button>(Resource.Id.btnGrantPermissions)!;
        _btnBatteryOptimization = FindViewById<Button>(Resource.Id.btnBatteryOptimization)!;
        _btnStartStop = FindViewById<Button>(Resource.Id.btnStartStop)!;

        _viewHeartbeatDot = FindViewById<View>(Resource.Id.viewHeartbeatDot)!;
        _txtConnectionStatus = FindViewById<TextView>(Resource.Id.txtConnectionStatus)!;
        _txtElapsed = FindViewById<TextView>(Resource.Id.txtElapsed)!;
        _txtDataHealthHint = FindViewById<TextView>(Resource.Id.txtDataHealthHint)!;
        _txtHrValue = FindViewById<TextView>(Resource.Id.txtHrValue)!;
        _txtRrValue = FindViewById<TextView>(Resource.Id.txtRrValue)!;
        _txtHrvValue = FindViewById<TextView>(Resource.Id.txtHrvValue)!;
        _txtAccRate = FindViewById<TextView>(Resource.Id.txtAccRate)!;
        _txtAccXyz = FindViewById<TextView>(Resource.Id.txtAccXyz)!;
        _txtBattery = FindViewById<TextView>(Resource.Id.txtBattery)!;
        _txtRssi = FindViewById<TextView>(Resource.Id.txtRssi)!;
        _txtReconnects = FindViewById<TextView>(Resource.Id.txtReconnects)!;
        _txtSampleCounts = FindViewById<TextView>(Resource.Id.txtSampleCounts)!;
        _txtOutputFiles = FindViewById<TextView>(Resource.Id.txtOutputFiles)!;

        _btnScan = FindViewById<Button>(Resource.Id.btnScan)!;
        _txtSelectedDevice = FindViewById<TextView>(Resource.Id.txtSelectedDevice)!;
        _layoutScannedDevices = FindViewById<LinearLayout>(Resource.Id.layoutScannedDevices)!;

        _chkLogRr = FindViewById<CheckBox>(Resource.Id.chkLogRr)!;
        _chkLogAcc = FindViewById<CheckBox>(Resource.Id.chkLogAcc)!;
        _chkLogHr = FindViewById<CheckBox>(Resource.Id.chkLogHr)!;
        _spnAccRate = FindViewById<Spinner>(Resource.Id.spnAccRate)!;
        _txtDiagnosticLog = FindViewById<TextView>(Resource.Id.txtDiagnosticLog)!;
    }

    private void SetupAccRateSpinner()
    {
        var labels = AccRateOptions.Select(r => $"{r} Hz").ToArray();
        var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, labels);
        adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _spnAccRate.Adapter = adapter;
    }

    private void LoadSavedPreferences()
    {
        var prefs = GetSharedPreferences(PrefsName, FileCreationMode.Private);
        if (prefs is null)
            return;

        _selectedAddress = prefs.GetString(PrefDeviceAddress, null);
        _selectedName = prefs.GetString(PrefDeviceName, null);
        _selectedDeviceId = prefs.GetString(PrefDeviceId, null);

        _chkLogRr.Checked = prefs.GetBoolean(PrefLogRr, true);
        _chkLogAcc.Checked = prefs.GetBoolean(PrefLogAcc, true);
        _chkLogHr.Checked = prefs.GetBoolean(PrefLogHr, false);

        var savedRate = prefs.GetInt(PrefAccRateHz, 25);
        var idx = Array.IndexOf(AccRateOptions, savedRate);
        _spnAccRate.SetSelection(idx >= 0 ? idx : 0);

        UpdateSelectedDeviceText();
    }

    private void SaveSelectedDevice()
    {
        var prefs = GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutString(PrefDeviceAddress, _selectedAddress);
        editor?.PutString(PrefDeviceName, _selectedName);
        editor?.PutString(PrefDeviceId, _selectedDeviceId);
        editor?.Apply();
    }

    private void SaveStreamPreferences()
    {
        var prefs = GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(PrefLogRr, _chkLogRr.Checked);
        editor?.PutBoolean(PrefLogAcc, _chkLogAcc.Checked);
        editor?.PutBoolean(PrefLogHr, _chkLogHr.Checked);
        editor?.PutInt(PrefAccRateHz, GetSelectedAccRateHz());
        editor?.Apply();
    }

    private int GetSelectedAccRateHz()
    {
        var pos = _spnAccRate.SelectedItemPosition;
        return pos >= 0 && pos < AccRateOptions.Length ? AccRateOptions[pos] : 25;
    }

    private void UpdateSelectedDeviceText()
    {
        if (string.IsNullOrWhiteSpace(_selectedAddress))
        {
            _txtSelectedDevice.Text = "No Polar H10 selected — tap Scan";
        }
        else
        {
            _txtSelectedDevice.Text = $"{_selectedName ?? "Polar H10"}  ({_selectedDeviceId ?? BleConstants.ExtractDeviceId(_selectedName, _selectedAddress)})\n{_selectedAddress}";
        }
    }

    private string[] GetRequiredRuntimePermissions()
    {
        var list = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            list.Add(Manifest.Permission.BluetoothScan);
            list.Add(Manifest.Permission.BluetoothConnect);
        }
        else
        {
            list.Add(Manifest.Permission.AccessFineLocation);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            list.Add(Manifest.Permission.PostNotifications);
        }

        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            list.Add(Manifest.Permission.WriteExternalStorage);
        }

        return [.. list];
    }

    private string[] GetMissingRuntimePermissions() =>
        GetRequiredRuntimePermissions()
            .Where(p => CheckSelfPermission(p) != Permission.Granted)
            .ToArray();

    private bool IsIgnoringBatteryOptimizations()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(23))
            return true;

        var pm = GetSystemService(PowerService) as PowerManager;
        return pm?.IsIgnoringBatteryOptimizations(PackageName) ?? false;
    }

    private void RefreshPermissionsCard()
    {
        var missing = GetMissingRuntimePermissions();
        var bleOk = missing.All(p => !p.Contains("BLUETOOTH", StringComparison.OrdinalIgnoreCase) && !p.Contains("LOCATION", StringComparison.OrdinalIgnoreCase));
        var notifOk = missing.All(p => !p.Contains("NOTIFICATION", StringComparison.OrdinalIgnoreCase));
        var batteryOk = IsIgnoringBatteryOptimizations();

        var needsAttention = missing.Length > 0 || !batteryOk;
        _cardPermissions.Visibility = needsAttention ? ViewStates.Visible : ViewStates.Gone;
        if (!needsAttention)
            return;

        _txtPermissionsStatus.Text =
            $"BLE: {(bleOk ? "OK" : "Missing")}   ·   " +
            $"Notif: {(notifOk ? "OK" : "Missing")}   ·   " +
            $"Battery: {(batteryOk ? "Unrestricted" : "Optimized (Tap to fix)")}";

        _btnGrantPermissions.Visibility = missing.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        _btnBatteryOptimization.Visibility = !batteryOk ? ViewStates.Visible : ViewStates.Gone;
        _btnBatteryOptimization.Text = "Fix Battery Optim.";
    }

    private void RequestMissingPermissions()
    {
        var missing = GetMissingRuntimePermissions();
        if (missing.Length == 0)
        {
            Toast.MakeText(this, "All runtime permissions are already granted.", ToastLength.Short)?.Show();
            return;
        }

        RequestPermissions(missing, PermissionRequestCode);
    }

    private void OpenBatteryOptimizationPrompt()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(23))
            return;

        try
        {
            if (!IsIgnoringBatteryOptimizations())
            {
                var intent = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(global::Android.Net.Uri.Parse($"package:{PackageName}"));
                StartActivity(intent);
            }
            else
            {
                var intent = new Intent(Settings.ActionIgnoreBatteryOptimizationSettings);
                StartActivity(intent);
            }
        }
        catch
        {
            try
            {
                StartActivity(new Intent(Settings.ActionIgnoreBatteryOptimizationSettings));
            }
            catch
            {
                Toast.MakeText(this, "Open Android Settings -> Apps -> Polar H10 Logger -> Battery -> Unrestricted.", ToastLength.Long)?.Show();
            }
        }
    }

    private void ToggleScan()
    {
        if (_scanner is null)
            return;

        if (_scanner.IsScanning)
        {
            StopScanIfRunning();
            return;
        }

        var missing = GetMissingRuntimePermissions();
        if (missing.Any(p => p.Contains("BLUETOOTH", StringComparison.OrdinalIgnoreCase) || p.Contains("LOCATION", StringComparison.OrdinalIgnoreCase)))
        {
            RequestMissingPermissions();
            return;
        }

        _layoutScannedDevices.RemoveAllViews();
        if (_scanner.StartScan())
        {
            _btnScan.Text = "Stop Scan";
            Toast.MakeText(this, "Scanning for Polar H10 straps (wear strap to wake BLE)...", ToastLength.Short)?.Show();
        }
    }

    private void StopScanIfRunning()
    {
        if (_scanner is not null && _scanner.IsScanning)
        {
            _scanner.StopScan();
            _btnScan.Text = "Scan";
        }
    }

    private void OnScannedDevicesUpdated(IReadOnlyList<DiscoveredPolarDevice> devices)
    {
        RunOnUiThread(() =>
        {
            _layoutScannedDevices.RemoveAllViews();

            foreach (var dev in devices)
            {
                var row = new Button(this)
                {
                    Text = $"{dev.Name}  ·  {dev.RssiDbm} dBm\n{dev.Address}",
                    TextAlignment = TextAlignment.ViewStart,
                };
                row.SetAllCaps(false);
                row.SetTextColor(Color.ParseColor("#E6EDF3"));
                row.SetBackgroundResource(Resource.Drawable.bg_btn_secondary);
                row.SetPadding(24, 16, 24, 16);

                var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = 12,
                };
                row.LayoutParameters = lp;

                row.Click += (_, _) =>
                {
                    _selectedAddress = dev.Address;
                    _selectedName = dev.Name;
                    _selectedDeviceId = dev.DeviceId;
                    SaveSelectedDevice();
                    UpdateSelectedDeviceText();
                    StopScanIfRunning();
                    _layoutScannedDevices.RemoveAllViews();
                    Toast.MakeText(this, $"Selected {dev.Name}", ToastLength.Short)?.Show();
                };

                _layoutScannedDevices.AddView(row);
            }
        });
    }

    private void OnScanFailed(string error)
    {
        RunOnUiThread(() =>
        {
            _btnScan.Text = "Scan";
            Toast.MakeText(this, error, ToastLength.Long)?.Show();
        });
    }

    private void OnStartStopClicked()
    {
        if (PolarRecordingService.IsRecordingActive)
        {
            ConfirmStopRecording();
            return;
        }

        var missing = GetMissingRuntimePermissions();
        if (missing.Length > 0)
        {
            RequestMissingPermissions();
            Toast.MakeText(this, "Please grant BLE and Notification permissions first.", ToastLength.Long)?.Show();
            return;
        }

        if (string.IsNullOrWhiteSpace(_selectedAddress))
        {
            Toast.MakeText(this, "Select a Polar H10 device first (tap Scan).", ToastLength.Long)?.Show();
            return;
        }

        if (!_chkLogRr.Checked && !_chkLogAcc.Checked && !_chkLogHr.Checked)
        {
            Toast.MakeText(this, "Enable at least one stream (RR, ACC, or HR).", ToastLength.Short)?.Show();
            return;
        }

        StopScanIfRunning();
        SaveStreamPreferences();

        var name = _selectedName ?? "Polar H10";
        var deviceId = _selectedDeviceId ?? BleConstants.ExtractDeviceId(name, _selectedAddress);
        var config = new RecordingConfig(
            _selectedAddress,
            name,
            deviceId,
            LogRr: _chkLogRr.Checked,
            LogAcc: _chkLogAcc.Checked,
            LogHr: _chkLogHr.Checked,
            AccSampleRateHz: GetSelectedAccRateHz(),
            AccRangeG: 8);

        PolarRecordingService.StartRecording(this, config);
    }

    private void ConfirmStopRecording()
    {
        var builder = new AlertDialog.Builder(this);
        builder.SetTitle("Stop Recording?");
        builder.SetMessage("This will gracefully stop the Polar H10 ACC stream and flush/close all active log files.");
        builder.SetPositiveButton("Stop Recording", (_, _) => PolarRecordingService.StopRecording(this));
        builder.SetNegativeButton("Keep Recording", (_, _) => { });
        builder.Show();
    }

    private void OnServiceSnapshotChanged(TelemetrySnapshot snapshot)
    {
        RunOnUiThread(() => RenderTelemetry(snapshot));
    }

    private void OnServiceLogEntryAdded(string _)
    {
        RunOnUiThread(RenderDiagnosticLogs);
    }

    private void RenderTelemetry(TelemetrySnapshot s)
    {
        var active = s.ConnectionState != PolarConnectionState.Idle;

        _btnStartStop.Text = active ? "Stop Recording" : "Start Recording";
        _btnStartStop.SetBackgroundResource(active ? Resource.Drawable.bg_btn_stop : Resource.Drawable.bg_btn_start);

        _chkLogRr.Enabled = !active;
        _chkLogAcc.Enabled = !active;
        _chkLogHr.Enabled = !active;
        _spnAccRate.Enabled = !active;
        _btnScan.Enabled = !active;

        _txtConnectionStatus.Text = s.StatusMessage;

        // Live data heartbeat indicator color
        var dotColor = s.DataHealth switch
        {
            DataHealthStatus.Healthy => Color.ParseColor("#2EA043"),
            DataHealthStatus.Stalled => Color.ParseColor("#D29922"),
            DataHealthStatus.Disconnected => Color.ParseColor("#DA3633"),
            _ => Color.ParseColor("#484F58"),
        };
        if (_viewHeartbeatDot.Background is GradientDrawable gd)
            gd.SetColor(dotColor);

        _txtDataHealthHint.Text = s.DataHealth switch
        {
            DataHealthStatus.Healthy => "Live data flowing (< 3s ago) · Safe to turn screen off",
            DataHealthStatus.Stalled => "Connected — waiting for fresh packets (watchdog active)",
            DataHealthStatus.Disconnected => "BLE disconnected — auto-reconnect running indefinitely",
            _ => "Heartbeat turns green only when packets arrived in the last 3s.",
        };

        var elapsed = s.StartedAtUtc.HasValue && active
            ? DateTime.UtcNow - s.StartedAtUtc.Value
            : TimeSpan.Zero;
        _txtElapsed.Text = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";

        _txtHrValue.Text = s.HeartRateBpm.HasValue ? $"{s.HeartRateBpm.Value} bpm" : "-- bpm";
        _txtRrValue.Text = s.LastRrMs.HasValue ? $"{s.LastRrMs.Value} ms" : "-- ms";
        _txtHrvValue.Text = s.HrvRmssdMs.HasValue ? $"{Math.Round(s.HrvRmssdMs.Value).ToString(CultureInfo.InvariantCulture)} ms" : "-- ms";

        _txtAccRate.Text = s.MeasuredAccHz > 0.1
            ? $"ACC: {s.MeasuredAccHz.ToString("F1", CultureInfo.InvariantCulture)} Hz (target {s.ConfiguredAccHz} Hz)"
            : $"ACC: -- Hz (target {s.ConfiguredAccHz} Hz)";

        _txtAccXyz.Text = s.LastAccX.HasValue
            ? $"X: {s.LastAccX.Value,5}  Y: {s.LastAccY!.Value,5}  Z: {s.LastAccZ!.Value,5} mg"
            : "X:    --  Y:    --  Z:    -- mg";

        if (s.BatteryPercent.HasValue)
        {
            _txtBattery.Text = s.IsBatteryLow
                ? $"Battery: {s.BatteryPercent.Value}% LOW!"
                : $"Battery: {s.BatteryPercent.Value}%";
            _txtBattery.SetTextColor(s.IsBatteryLow ? Color.ParseColor("#D29922") : Color.ParseColor("#E6EDF3"));
        }
        else
        {
            _txtBattery.Text = "Battery: --%";
            _txtBattery.SetTextColor(Color.ParseColor("#8B949E"));
        }

        _txtRssi.Text = s.RssiDbm.HasValue ? $"RSSI: {s.RssiDbm.Value} dBm" : "RSSI: -- dBm";
        _txtReconnects.Text = $"Reconnects: {s.ReconnectCount}";
        _txtSampleCounts.Text = $"Samples: RR {s.RrSampleCount:N0} · ACC {s.AccSampleCount:N0} · Seg #{s.SegmentInfo.SegmentIndex}";

        var files = new List<string>();
        if (!string.IsNullOrEmpty(s.SegmentInfo.RrFileName))
            files.Add($"{s.SegmentInfo.RrFileName} ({FormatBytes(s.SegmentInfo.RrBytes)})");
        if (!string.IsNullOrEmpty(s.SegmentInfo.AccFileName))
            files.Add($"{s.SegmentInfo.AccFileName} ({FormatBytes(s.SegmentInfo.AccBytes)})");
        if (!string.IsNullOrEmpty(s.SegmentInfo.HrFileName))
            files.Add($"{s.SegmentInfo.HrFileName} ({FormatBytes(s.SegmentInfo.HrBytes)})");

        _txtOutputFiles.Text = files.Count > 0
            ? string.Join("\n", files)
            : "Files: none active";
    }

    private void RenderDiagnosticLogs()
    {
        var logs = PolarRecordingService.GetRecentLogs();
        if (logs.Count == 0)
        {
            _txtDiagnosticLog.Text = "No events yet.";
            return;
        }

        var tail = logs.TakeLast(8);
        _txtDiagnosticLog.Text = string.Join("\n", tail);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}

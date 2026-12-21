# PolarH10Logger

An open-source Android BLE logger written in **C# (.NET 8 for Android)** for long-duration (8+ hour) overnight Polar H10 recording of R-R intervals and 25–200 Hz 3-axis accelerometer data, using output formats fully compatible with *Polar Sensor Logger* tools and parsers.

## Features

- **Independent stream toggles**: Log `_RR.txt`, `_ACC.txt` (`25 / 50 / 100 / 200 Hz`), and optional `_HR.txt` independently — BLE Heart Rate (`0x2A37`) stays active whenever either RR or HR logging is enabled.
- **Overnight BLE reliability**:
  - Strictly serialized GATT operation queue with per-operation timeouts and clean one-time PMD BLE bonding handshake.
  - **No-data watchdog**: Monitors enabled streams for stalls (`> 15s` on startup, `> 20s` mid-session), refreshes Android's GATT cache, rotates output segments, and reconnects automatically.
  - **Continuous auto-reconnect**: Bounded backoff (`2s, 4s, 8s, 15s, 30s` max) repeating until you tap **Stop Recording**.
  - **PMD stream recovery & graceful teardown**: Automatically sends `Stop ACC (0x03, 0x02)` and retries `Start ACC` if the sensor reports `ALREADY_IN_STATE (0x06)`, and cleanly stops the ACC stream before disconnecting on user Stop.
- **Zero-drift segment rotation & monotonic timestamps**: Automatically rotates to fresh timestamped segment files across reconnects or gaps `> 5s`, and clamps per-stream phone timestamps monotonically across BLE packet jitter.
- **Background persistence**: Runs as an Android `connectedDevice` Foreground Service with a `PARTIAL_WAKE_LOCK`, live silent status notification, and 5-second periodic disk flushes.
- **Bedroom-friendly dark UI**:
  - Live data heartbeat indicator (green only when fresh packets arrived in the last 3 seconds).
  - Live **Heart Rate (bpm)**, **Last RR (ms)**, **HRV (ms)**, **ACC rate & X/Y/Z (mg)**, **Battery %** (with `<= 20%` low-battery warning), **Signal (dBm)**, elapsed time, and active file sizes.
  - 30-second auto-stop Polar H10 scanner, auto-hiding permissions/battery setup card, Stop confirmation dialog, and automatic telemetry reset on Stop.
- **Flexible output folder**: Defaults to **`Documents/PolarLogs/`** via Android MediaStore (ready for Syncthing and USB MTP without special storage permissions), with a top-right `⋮` menu to change the output folder, open it in Android Files, or reset to default.

## Download

Grab the latest pre-built APK from [GitHub Releases](https://github.com/bajisci/PolarH10Logger/releases) (Android 8.0+, `arm64` / `arm`).

## Solution Structure

```text
PolarH10Logger.sln
├── src/
│   ├── PolarH10.Protocol/        # Pure .NET 8 BLE/PMD parser, delta ACC decoder, HRV calculator & session writer
│   ├── PolarH10.Android.Ble/     # Reusable .NET 8 Android BLE client, reconnect manager & ForegroundService
│   └── PolarH10Logger.Android/   # Standalone dark-mode Android app UI (.apk)
└── tests/
    └── PolarH10.Protocol.Tests/  # Fast xUnit tests runnable on Windows/Linux/macOS
```

## Output Files

Default directory: **`Documents/PolarLogs/`** (or your custom folder selected via the `⋮` menu):
- `Polar_H10_<DeviceId>_yyyyMMdd_HHmmss_RR.txt` (`Phone timestamp;RR-interval [ms]`)
- `Polar_H10_<DeviceId>_yyyyMMdd_HHmmss_ACC.txt` (`Phone timestamp;sensor timestamp [ns];X [mg];Y [mg];Z [mg]`)
- *(Optional)* `Polar_H10_<DeviceId>_yyyyMMdd_HHmmss_HR.txt` (`Phone timestamp;HR [bpm]`)
- `polar_logger_log.txt` (structured diagnostic event log)

## Building & Testing

### 1. Run Protocol Unit Tests (PC — no Android SDK required)
```powershell
dotnet test tests/PolarH10.Protocol.Tests/PolarH10.Protocol.Tests.csproj
```

### 2. Local Android APK Build Setup (one-time, Administrator PowerShell)
```powershell
# Install .NET 8 Android workload
dotnet workload install android

# Auto-install Microsoft OpenJDK 17 & Android SDK components (API 34 + build-tools + platform-tools)
dotnet build src/PolarH10Logger.Android/PolarH10Logger.Android.csproj -t:InstallAndroidDependencies -p:AcceptAndroidSDKLicenses=true
```

### 3. Build Release APK
```powershell
dotnet build src/PolarH10Logger.Android/PolarH10Logger.Android.csproj -c Release
```
Output APK: `src/PolarH10Logger.Android/bin/Release/net8.0-android/com.polarh10logger.app-Signed.apk`

## License

Licensed under the [MIT License](LICENSE).

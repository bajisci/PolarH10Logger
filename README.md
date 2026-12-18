# PolarH10Logger

Rock-solid, open-source Android BLE logger written in **C# (.NET 8 for Android)** for 8+ hour overnight Polar H10 recording (R-R intervals + 25–200 Hz 3-axis accelerometer), with **100% drop-in file compatibility** with *Polar Sensor Logger* consumers (including `O2Ring RDI Analyzer` / `PolarLogParser`).

## Why PolarH10Logger?

Built specifically to eliminate the overnight failure modes of *Polar Sensor Logger*:
- **No silent RR starvation**: BLE `0x2A37` always runs whenever either `RR` or `HR` logging is enabled.
- **Anti-zombie no-data watchdog**: Detects connected-but-zero-data hangs (`> 15s` on startup, `> 20s` mid-session), refreshes Android's BLE GATT cache, rotates segments, and reconnects automatically.
- **Never-give-up auto-reconnect**: Bounded backoff (`2s, 4s, 8s, 15s, 30s` max) repeating indefinitely until you tap **Stop Recording**.
- **Stuck-PMD recovery**: Automatically sends `Stop ACC (0x03, 0x02)` and retries `Start ACC` if the H10 responds with `ALREADY_IN_STATE (0x06)` or an error, and sends `Stop ACC` cleanly on user Stop.
- **Zero-drift segment rotation**: Automatically closes and opens fresh timestamped `_RR.txt` and `_ACC.txt` segment files across reconnects or gaps `> 5s`.
- **Foreground Service + Partial WakeLock + 5s periodic flush**: Survives screen-off / Doze overnight without losing buffered data.
- **Bedroom-friendly dark UI**: Live data heartbeat dot (green only when packets arrived in the last 3s), battery `%` with `<= 20%` low-battery warning, live RSSI, and Stop confirmation dialog.

## Solution Structure

```text
PolarH10Logger.sln
├── src/
│   ├── PolarH10.Protocol/        # Pure .NET 8 BLE/PMD parser, delta ACC decoder, session writer
│   ├── PolarH10.Android.Ble/     # Reusable .NET 8 Android BLE client, reconnect manager & ForegroundService
│   └── PolarH10Logger.Android/   # Standalone dark-mode Android app UI (.apk)
└── tests/
    └── PolarH10.Protocol.Tests/  # Fast xUnit tests runnable on Windows/Linux/macOS
```

## Output Files

Saved to **`Documents/PolarLogs/`** (public Android Documents directory via MediaStore — ready for Syncthing and USB MTP out of the box):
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

### 3. Build & Install Debug APK
```powershell
dotnet build src/PolarH10Logger.Android/PolarH10Logger.Android.csproj -c Release
```
Output APK: `src/PolarH10Logger.Android/bin/Release/net8.0-android/com.polarh10logger.app-Signed.apk`

See [DESIGN_SPEC.md](DESIGN_SPEC.md) for the complete architecture and protocol specification.

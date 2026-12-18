# PolarH10Logger — Design & Architecture Specification

> **Handoff Context**: This standalone, open-source Android BLE logger is built in **C# (.NET 8 for Android)** to replace the unreliable third-party *Polar Sensor Logger* app for overnight Polar H10 recording (RR intervals + 25 Hz 3-axis accelerometer). Its BLE core library is intentionally decoupled so it can later be dropped straight into the Android port of `O2Ring RDI Analyzer` (`C:\Users\Bajisci\DevC\RDI_CalculatorC#`).

---

## 1. Goals & Design Principles

1. **Rock-solid 8+ hour overnight BLE recording** on Android (12–15+), built specifically to eliminate the failure modes seen in *Polar Sensor Logger*:
   - Connected-but-zero-data hangs (stuck PMD state or missing HR/RR subscription coupling)
   - Mid-night BLE dropouts where reconnection stalls after 1–2 attempts
   - Stuck Polar H10 PMD stream state when a session ends abnormally
   - Stale Android Bluetooth GATT cache requiring phone reboots
   - Unflushed buffers lost if the OS kills the process
2. **100% Drop-In File Compatibility** with existing Polar Sensor Logger consumers (specifically `RdiCalculator.Core.Parsing.PolarLogParser` in `C:\Users\Bajisci\DevC\RDI_CalculatorC#`).
3. **Reusable C# Library Architecture**: Keep BLE protocol encoding/decoding, packet parsing, file writing, and reconnect logic cleanly separated from the Android UI so both this standalone app (`.apk` on GitHub Releases) and a future Avalonia/.NET Android sleep tracker can consume the exact same library.
4. **Bedroom-friendly minimal UI**: Dark theme, instant visual proof that packets are *actually* arriving (not just "Connected"), live battery % + RSSI, and one-tap Start/Stop.

---

## 2. Recommended Solution Structure

```text
PolarH10Logger/
  PolarH10Logger.sln
  DESIGN_SPEC.md
  README.md
  src/
    PolarH10.Protocol/             # Pure .NET 8 class library (zero Android dependencies, 100% unit-testable on PC)
      BleConstants.cs              # GATT Service/Characteristic UUIDs & PMD opcodes
      HrMeasurementParser.cs       # Standard BLE 0x2A37 parser (HR bpm + uint16 1/1024s RR -> ms)
      PmdProtocol.cs               # PMD Control Point command builder, response parser, ACC frame decoder (raw + delta)
      PolarSessionWriter.cs        # Drop-in _RR.txt / _ACC.txt / optional _HR.txt writer + gap-based segment rotation
      Models/                      # Immutable records for HrSample, RrSample, AccSample, StreamStatus, Diagnostics
    PolarH10.Android.Ble/          # .NET 8 Android class library (reusable in future Avalonia Android app!)
      PolarBleClient.cs            # Serialized GATT operation queue, MTU negotiation, GATT cache refresh
      PolarConnectionManager.cs    # Bounded backoff auto-reconnect + no-data watchdog + stuck-PMD recovery
      PolarRecordingService.cs     # Android ForegroundService (ConnectedDevice) + PARTIAL_WAKE_LOCK + notification
    PolarH10Logger.Android/        # Thin standalone Android app UI
      MainActivity.cs              # Permissions (BLE Scan/Connect, Notifications, Battery Optimization), UI binding
      Resources/                   # Dark-mode layout & icons
  tests/
    PolarH10.Protocol.Tests/       # xUnit tests runnable via `dotnet test` on Windows/Linux/macOS
```

**Why split `PolarH10.Protocol` from `PolarH10.Android.Ble`?**
- All tricky binary parsing (BLE `0x2A37` RR unpacking, PMD delta-compressed ACC frames, timestamp reconstruction, segment rotation) can be exhaustively verified with fast `dotnet test` unit tests on Windows without needing an emulator.
- Later, `RdiCalculator.Android` can reference `PolarH10.Protocol` + `PolarH10.Android.Ble` directly (project reference or NuGet package) with zero code duplication.

---

## 3. Polar H10 BLE Protocol Requirements

Talk directly to standard Android `Android.Bluetooth.BluetoothGatt` (no heavy third-party Polar SDK wrapper needed):

### A. Heart Rate + RR Intervals (Standard BLE Heart Rate Service)
- **Service UUID**: `0000180d-0000-1000-8000-00805f9b34fb`
- **Characteristic UUID (HR Measurement)**: `00002a37-0000-1000-8000-00805f9b34fb`
- **Descriptor (CCCD)**: `00002902-0000-1000-8000-00805f9b34fb` (write `ENABLE_NOTIFICATION_VALUE`)
- **Packet layout (`0x2A37`)**:
  - Byte 0 = `flags`:
    - Bit 0 (`0x01`): `0` = uint8 HR, `1` = uint16 HR
    - Bit 3 (`0x08`): Energy Expended present (skip 2 bytes if set)
    - Bit 4 (`0x10`): **RR-Interval(s) present** — remaining bytes are little-endian `uint16` values in units of **1/1024 seconds**.
  - Convert each raw `uint16` to milliseconds: `ms = (int)Math.Round(raw * 1000.0 / 1024.0)` (or keep exact double precision when reconstructing sub-packet timestamps). A single BLE packet commonly carries 0, 1, or 2+ RR beats.
- **Important coupling**: Always subscribe to `0x2A37` whenever **either** `RR` or `HR` logging is enabled (fixing Polar Sensor Logger's bug where unchecking `HR` silently starves `RR`).

### B. Battery Level (Standard BLE Battery Service)
- **Service UUID**: `0000180f-0000-1000-8000-00805f9b34fb`
- **Characteristic UUID**: `00002a19-0000-1000-8000-00805f9b34fb` (single uint8 percentage `0–100`)
- Read on connect (and periodically, e.g., every 30 min) and warn the user in the UI if battery is `<= 20%` (low CR2025 coin cells often still broadcast HR while dropping PMD ACC streams overnight).

### C. Accelerometer (Polar Measurement Data — PMD Service)
- **Service UUID**: `fb005c80-02e7-f387-1cad-8acd2d8df0c8`
- **PMD Control Point**: `fb005c81-02e7-f387-1cad-8acd2d8df0c8` (enable **Indications** via CCCD `0x2902` first!)
- **PMD Data**: `fb005c82-02e7-f387-1cad-8acd2d8df0c8` (enable **Notifications** via CCCD `0x2902`)
- **Required startup sequence (strictly serialized through a GATT command queue)**:
  1. Connect (`autoConnect = false` for fast initial connect, `BluetoothTransports.Le`).
  2. Request MTU `247` (wait for `OnMtuChanged`).
  3. Discover services (wait for `OnServicesDiscovered`).
  4. Enable indications on PMD Control Point (`0x02, 0x00`), wait for `OnDescriptorWrite`.
  5. Enable notifications on PMD Data (`0x01, 0x00`), wait for `OnDescriptorWrite`.
  6. Enable notifications on HR Measurement `0x2A37`, wait for `OnDescriptorWrite`.
  7. Read Battery Level `0x2A19` (optional, non-blocking failure).
  8. Query or start PMD ACC stream by writing to PMD Control Point:
     - Start ACC (`25 Hz`, `16-bit`, `8G` or `2G` — query supported settings via `0x01, 0x02` first so we always pick a firmware-supported combination, preferring `25 Hz`, `16-bit`, `8G` or `2G`).
     - Wait for Control Point indication response (`0xF0`, opcode `0x02`, type `0x02`, status byte).
     - **Stuck-PMD recovery**: If status is `ALREADY_IN_STATE` (`0x06`) or error, send **Stop ACC (`0x03, 0x02`)**, wait for response, then retry **Start ACC**.
- **PMD ACC Data Frame Parsing**:
  - Byte 0: Measurement type (`0x02` = ACC)
  - Bytes 1–8: `uint64` little-endian sensor timestamp in nanoseconds (Polar epoch `2000-01-01T00:00:00Z`)
  - Byte 9: Frame type:
    - `0x00` (uncompressed): sequential `int16` (or `int8`/`int24` per resolution) X, Y, Z samples in **milli-g (`mg`)**.
    - `0x80` (delta-compressed — **commonly sent by Polar H10 firmware 3.x+**): reference sample (X0, Y0, Z0) followed by bit-packed signed delta frames. **Must implement and unit-test both `0x00` and `0x80` frame types.**
  - **Do NOT remap or filter sensor axes** — log raw Polar H10 `X [mg]`, `Y [mg]`, `Z [mg]` unmodified so downstream torso-position classifiers work identically.

---

## 4. Reliability & Overnight Hardening

1. **Strict GATT Operation Queue**: Android silently drops concurrent BLE writes/reads. Every `ReadCharacteristic`, `WriteCharacteristic`, `WriteDescriptor`, and `RequestMtu` must execute sequentially with a per-operation timeout (e.g., 5s).
2. **Android Foreground Service + WakeLock**:
   - Run recording inside a `ForegroundService` with `android:foregroundServiceType="connectedDevice"` (Android 14/15 requirement).
   - Hold a `PowerManager.WakeLock` (`WakeLockFlags.Partial`) while recording and release it cleanly on Stop.
   - Show a persistent notification displaying live state (`Recording · 62 bpm · 25 Hz ACC · 03:42:10` or `Reconnecting (attempt #2)...`).
3. **Never-Give-Up Auto-Reconnect**:
   - On unexpected `OnConnectionStateChange(Disconnected)`:
     - Close the dead `BluetoothGatt` cleanly.
     - Refresh GATT cache (reflection call to hidden `BluetoothGatt.refresh()`).
     - Reconnect loop with bounded backoff (e.g., `2s, 4s, 8s, 15s, 30s` max, repeating indefinitely until user clicks **Stop**).
     - Re-run full service discovery + MTU + subscriptions + PMD Start ACC.
4. **No-Data Watchdog (Anti-Zombie Check)**:
   - While state is `Recording`, track `lastRrPacketUtc` and `lastAccPacketUtc`.
   - If connected for `> 15s` with **zero** packets received on an enabled stream (or `> 20s` silence mid-session while still reporting "Connected"), log a watchdog trigger, cleanly disconnect + refresh GATT cache, and run the reconnect cycle automatically.
5. **Graceful Teardown on Stop**:
   - Send `Stop ACC (0x03, 0x02)` to PMD Control Point before disconnecting so the H10 never gets left in a wedged PMD state.
   - Flush and close all file streams before releasing wake lock / stopping foreground service.
6. **Periodic Flush**: Flush stream writers every 5 seconds so an unexpected crash or phone reboot loses at most a few seconds of data.
7. **Diagnostic Log**: Append structured timestamped events to `Documents/PolarLogs/polar_logger_log.txt` (connect/disconnect GATT status codes, RSSI, battery %, PMD control responses, reconnect counts, watchdog triggers).

---

## 5. Exact Output File Formats (Drop-In Compatibility)

Default folder: **`Documents/PolarLogs/`** (public Android Documents directory so **Syncthing** and USB MTP work out of the box, matching existing PC sync setups).

### Filenames
Matched by `PolarLogParser.TryClassifyPolarFile` (`(\d{8})_(\d{6})_(ACC|RR)\.(txt|csv)$`):
- `Polar_H10_<DeviceId>_yyyyMMdd_HHmmss_RR.txt`
- `Polar_H10_<DeviceId>_yyyyMMdd_HHmmss_ACC.txt`
- *(Optional, off by default)* `Polar_H10_<DeviceId>_yyyyMMdd_HHmmss_HR.txt`

Where `<DeviceId>` is the 8-char hex Polar ID parsed from the BLE device name (e.g. `Polar H10 12345678` → `12345678`), and `yyyyMMdd_HHmmss` is **local phone wall-clock time** when that segment file opened.

### `_RR.txt` Format (UTF-8, semicolon-delimited)
```text
Phone timestamp;RR-interval [ms]
2026-12-14T22:50:20.672;691
2026-12-14T22:50:21.363;702
2026-12-14T22:50:22.065;714
```
- Timestamp format: ISO-8601 local time `yyyy-MM-dd'T'HH:mm:ss.fff` (no timezone suffix).
- When a single BLE `0x2A37` packet contains multiple RR beats, space their phone timestamps appropriately (or back-calculate from packet arrival time minus remaining intervals).

### `_ACC.txt` Format (UTF-8, semicolon-delimited)
```text
Phone timestamp;sensor timestamp [ns];X [mg];Y [mg];Z [mg]
2026-12-14T22:50:27.757;599616097687917568;-262;-962;-108
2026-12-14T22:50:27.797;599616097727917568;-262;-964;-110
```
- `Phone timestamp`: `yyyy-MM-dd'T'HH:mm:ss.fff` interpolated per sample within the PMD packet using the configured sample rate (`40 ms` per sample at `25 Hz`).
- `sensor timestamp [ns]`: Polar H10 nanosecond timestamp interpolated per sample in the packet.
- `X [mg];Y [mg];Z [mg]`: signed integers in milli-g.

### CRITICAL: Segment Rotation on Reconnect Gaps
`RdiCalculator.Core`'s `PolarLogParser.ParseRrSamplesInto` anchors each `_RR.txt` file to its **first row's timestamp** and advances beat times cumulatively (`cumMs += ms`), while `DiscoverLocalPolarSessions` automatically stitches **multiple segment files** from the same night together.
- **Rule**: Whenever a BLE disconnect/reconnect gap exceeds **5 seconds** (or on every reconnect after a disconnect), **close the old `_RR.txt` and `_ACC.txt` files and open new timestamped segment files** (e.g., `..._012510_RR.txt`, `..._012510_ACC.txt`). This guarantees zero timestamp drift across overnight dropouts.

---

## 6. UI / UX Scope (v1)

Keep v1 focused and rock-solid:
- **Device picker**: Scan for BLE devices named `Polar H10*`, show RSSI, save last selected MAC/DeviceId for one-tap reuse.
- **Stream toggles**:
  - `RR Intervals` (checked by default)
  - `Accelerometer (25 Hz)` (checked by default; optional rate picker `25 / 50 / 100 / 200 Hz`)
  - `Heart Rate (_HR.txt)` (unchecked by default — note: BLE `0x2A37` still runs for RR!)
- **Live telemetry card**:
  - Connection status badge + **live data heartbeat indicator** (green only when packets arrived in the last 3s; amber/red if stalled)
  - Live **HR (bpm)** & **last RR (ms)**
  - Live **ACC rate (Hz)** & **X / Y / Z (mg)**
  - **Battery %** + **RSSI (dBm)**
  - Elapsed time, reconnect counter, current output filenames & sizes
- **Primary action**: Large **Start Recording** / **Stop Recording** button (with confirmation prompt on Stop so you don't accidentally bump it mid-night).
- **Permissions & reliability check**: One-tap prompts for `BLUETOOTH_SCAN`, `BLUETOOTH_CONNECT`, `POST_NOTIFICATIONS`, and "Disable Battery Optimization (Unrestricted)" status indicator.

---

## 7. Local Dev Environment Notes

As of 2026-12-17 on the developer's Windows machine:
- **Installed SDK**: `.NET 8.0.428` (`C:\Program Files\dotnet\sdk`)
- **Installed .NET Workloads**: None yet (`dotnet workload list` is empty) — first setup step is checking for an existing Android SDK / OpenJDK on the machine and running `dotnet workload install android` (plus installing Android SDK/platform-tools if not present).
- **Target test device**: Motorola `moto g stylus - 2025` (Android 14/15) + Polar H10 chest strap.
- **Reference consumer repo**: `C:\Users\Bajisci\DevC\RDI_CalculatorC#` (specifically `src/RdiCalculator.Core/Parsing/PolarLogParser.cs`).
- **Git hygiene**: Never commit personal health logs (`*.txt` recordings) or signing keystores (`*.keystore`, `*.jks`); include a thorough `.gitignore` from commit #1.

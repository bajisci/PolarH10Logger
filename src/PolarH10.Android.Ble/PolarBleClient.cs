using Android.Bluetooth;
using Android.Content;
using Java.Util;
using PolarH10.Protocol;
using PolarH10.Protocol.Models;

namespace PolarH10.Android.Ble;

/// <summary>
/// Direct Android BluetoothGatt client for Polar H10 implementing the strict serialized
/// startup sequence, MTU 247 negotiation, GATT cache refresh, HR/RR subscription coupling,
/// PMD ACC negotiation + stuck-PMD recovery, and graceful teardown.
/// </summary>
public sealed class PolarBleClient : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultGattTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PmdIndicationTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan BondingTimeout = TimeSpan.FromSeconds(45);

    private static readonly UUID HeartRateServiceJavaUuid = UUID.FromString(BleConstants.HeartRateServiceUuid.ToString())!;
    private static readonly UUID HeartRateMeasurementJavaUuid = UUID.FromString(BleConstants.HeartRateMeasurementUuid.ToString())!;
    private static readonly UUID BatteryServiceJavaUuid = UUID.FromString(BleConstants.BatteryServiceUuid.ToString())!;
    private static readonly UUID BatteryLevelJavaUuid = UUID.FromString(BleConstants.BatteryLevelUuid.ToString())!;
    private static readonly UUID CccdJavaUuid = UUID.FromString(BleConstants.ClientCharacteristicConfigUuid.ToString())!;
    private static readonly UUID PmdServiceJavaUuid = UUID.FromString(BleConstants.PmdServiceUuid.ToString())!;
    private static readonly UUID PmdControlPointJavaUuid = UUID.FromString(BleConstants.PmdControlPointUuid.ToString())!;
    private static readonly UUID PmdDataJavaUuid = UUID.FromString(BleConstants.PmdDataUuid.ToString())!;

    private readonly Context _context;
    private readonly DiagnosticLogWriter? _log;
    private readonly GattOperationQueue _queue = new();
    private readonly GattCallback _callback;
    private readonly object _sync = new();

    private BluetoothGatt? _gatt;
    private BluetoothGattCharacteristic? _hrChar;
    private BluetoothGattCharacteristic? _batteryChar;
    private BluetoothGattCharacteristic? _pmdCpChar;
    private BluetoothGattCharacteristic? _pmdDataChar;

    private TaskCompletionSource<bool>? _connectTcs;
    private TaskCompletionSource<int>? _mtuTcs;
    private TaskCompletionSource<bool>? _servicesTcs;
    private TaskCompletionSource<bool>? _descriptorWriteTcs;
    private TaskCompletionSource<bool>? _charWriteTcs;
    private TaskCompletionSource<byte[]>? _charReadTcs;
    private TaskCompletionSource<int>? _rssiTcs;
    private TaskCompletionSource<PmdControlResponse>? _pmdResponseTcs;

    private int _negotiatedMtu = 23;
    private PmdAccSettings _activeAccSettings = new(25, 16, 8);
    private ulong _previousAccTimestampNs;
    private bool _isConnected;
    private bool _disposed;

    public PolarBleClient(Context context, DiagnosticLogWriter? log = null)
    {
        _context = context.ApplicationContext ?? context;
        _log = log;
        _callback = new GattCallback(this);
    }

    public bool IsConnected
    {
        get { lock (_sync) return _isConnected; }
    }

    public int NegotiatedMtu
    {
        get { lock (_sync) return _negotiatedMtu; }
    }

    public PmdAccSettings ActiveAccSettings
    {
        get { lock (_sync) return _activeAccSettings; }
    }

    public event Action<HrMeasurementPacket, DateTime>? HrMeasurementReceived;
    public event Action<AccDataPacket, DateTime>? AccDataReceived;
    public event Action<int>? BatteryLevelReceived;
    public event Action<int>? RssiReceived;
    public event Action<int>? Disconnected;
    public event Action<string>? StatusChanged;

    /// <summary>
    /// Executes the full Polar H10 serialized connection and stream startup sequence:
    /// Connect(autoConnect=false, LE) -> MTU 247 -> DiscoverServices ->
    /// Enable PMD CP Indications -> Enable PMD Data Notifications -> Enable HR/RR Notifications ->
    /// Read Battery -> Query PMD Settings -> Start ACC (with stuck-PMD Stop+Retry recovery).
    /// </summary>
    public async Task<PmdAccSettings?> ConnectAndStartAsync(RecordingConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var manager = _context.GetSystemService(Context.BluetoothService) as BluetoothManager
            ?? throw new InvalidOperationException("BluetoothManager unavailable.");
        var adapter = manager.Adapter
            ?? throw new InvalidOperationException("BluetoothAdapter unavailable.");
        if (!adapter.IsEnabled)
            throw new InvalidOperationException("Bluetooth is disabled.");

        var device = adapter.GetRemoteDevice(config.DeviceAddress)
            ?? throw new InvalidOperationException($"Could not resolve BLE device '{config.DeviceAddress}'.");

        _previousAccTimestampNs = 0UL;

        // 1. Connect (autoConnect = false, BluetoothTransports.Le)
        Log("BLE", $"Connecting to {config.DeviceName} ({config.DeviceAddress})...");
        await ConnectGattAsync(device, ct).ConfigureAwait(false);
        Log("BLE", "GATT connected.");

        // 2. Request MTU 247 (non-fatal if device negotiates smaller, unless disconnected)
        try
        {
            var mtu = await RequestMtuAsync(BleConstants.DesiredMtu, ct).ConfigureAwait(false);
            lock (_sync) _negotiatedMtu = mtu;
            Log("BLE", $"MTU negotiated: {mtu}");
        }
        catch (Exception ex) when (IsConnected && !ct.IsCancellationRequested)
        {
            Log("BLE", $"MTU request warning (continuing with default): {ex.Message}");
        }

        // 3. Discover services
        await DiscoverServicesAsync(ct).ConfigureAwait(false);
        ResolveCharacteristics();
        Log("BLE", $"Services discovered (HR={_hrChar is not null}, BAS={_batteryChar is not null}, PMD_CP={_pmdCpChar is not null}, PMD_DATA={_pmdDataChar is not null})");

        // 3b. Polar H10 PMD service (ACC) requires an encrypted/bonded BLE link on modern firmware.
        // Perform one-time bonding cleanly BEFORE writing PMD CCCD so Android never drops WriteDescriptor
        // into pending_enc_clcb and spams pairing notifications on 5s retries.
        if (config.LogAcc && _pmdCpChar is not null && device.BondState != Bond.Bonded)
        {
            await EnsureBondedAsync(device, ct).ConfigureAwait(false);
            if (!IsConnected)
                throw new IOException("BLE disconnected while completing pairing; reconnecting with saved bond.");

            // Small settle delay for link encryption + re-resolve services if GATT refreshed during bonding
            await Task.Delay(350, ct).ConfigureAwait(false);
        }

        // 4. Enable PMD Control Point Indications/Notifications (needed whenever PMD service is present)
        if (_pmdCpChar is not null && config.LogAcc)
        {
            var cccdValue = (_pmdCpChar.Properties & GattProperty.Indicate) != 0
                ? BleConstants.EnableIndicationValue
                : BleConstants.EnableNotificationValue;
            await SetCharacteristicNotificationAsync(_pmdCpChar, cccdValue, "PMD_CP indications", ct).ConfigureAwait(false);
            Log("PMD", "Enabled PMD Control Point indications.");
        }

        // 5. Enable PMD Data Notifications
        if (_pmdDataChar is not null && config.LogAcc)
        {
            await SetCharacteristicNotificationAsync(_pmdDataChar, BleConstants.EnableNotificationValue, "PMD_DATA notifications", ct).ConfigureAwait(false);
            Log("PMD", "Enabled PMD Data notifications.");
        }

        // 6. Enable HR Measurement (0x2A37) Notifications whenever EITHER RR or HR logging is enabled
        if (config.RequiresHrCharacteristic)
        {
            if (_hrChar is null)
                throw new InvalidOperationException("Polar H10 Heart Rate Measurement characteristic (0x2A37) not found.");

            await SetCharacteristicNotificationAsync(_hrChar, BleConstants.EnableNotificationValue, "HR 0x2A37 notifications", ct).ConfigureAwait(false);
            Log("BLE", "Enabled HR/RR (0x2A37) notifications.");
        }

        // 7. Read Battery Level (0x2A19) - optional, non-blocking failure
        _ = await ReadBatteryLevelAsync(ct).ConfigureAwait(false);

        // 8. Query and Start PMD ACC stream (with Stuck-PMD Stop + Retry recovery)
        if (config.LogAcc)
        {
            if (_pmdCpChar is null || _pmdDataChar is null)
                throw new InvalidOperationException("Polar H10 PMD service characteristics not found.");

            var settings = await NegotiateAndStartAccAsync(config, ct).ConfigureAwait(false);
            lock (_sync) _activeAccSettings = settings;
            return settings;
        }

        return null;
    }

    /// <summary>
    /// Reads Battery Level (0x2A19) through the serialized GATT queue. Returns null on failure.
    /// </summary>
    public async Task<int?> ReadBatteryLevelAsync(CancellationToken ct = default)
    {
        var gatt = _gatt;
        var batteryChar = _batteryChar;
        if (gatt is null || batteryChar is null || !IsConnected)
            return null;

        try
        {
            var data = await _queue.EnqueueAsync<byte[]>(
                "ReadBatteryLevel",
                tcs =>
                {
                    lock (_sync) _charReadTcs = tcs;
                    return gatt.ReadCharacteristic(batteryChar);
                },
                DefaultGattTimeout,
                ct).ConfigureAwait(false);

            if (data.Length > 0)
            {
                var pct = Math.Clamp((int)data[0], 0, 100);
                Log("BAS", $"Battery level: {pct}%{(pct <= BleConstants.LowBatteryWarningThresholdPercent ? " [LOW BATTERY WARNING]" : string.Empty)}");
                BatteryLevelReceived?.Invoke(pct);
                return pct;
            }
        }
        catch (Exception ex)
        {
            Log("BAS", $"Battery read skipped/failed: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Reads live RSSI (dBm) through the serialized GATT queue. Returns null on failure.
    /// </summary>
    public async Task<int?> ReadRemoteRssiAsync(CancellationToken ct = default)
    {
        var gatt = _gatt;
        if (gatt is null || !IsConnected)
            return null;

        try
        {
            var rssi = await _queue.EnqueueAsync<int>(
                "ReadRemoteRssi",
                tcs =>
                {
                    lock (_sync) _rssiTcs = tcs;
                    return gatt.ReadRemoteRssi();
                },
                DefaultGattTimeout,
                ct).ConfigureAwait(false);

            RssiReceived?.Invoke(rssi);
            return rssi;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gracefully stops PMD ACC streaming before disconnecting so the Polar H10 is never left wedged.
    /// </summary>
    public async Task GracefulStopAndCloseAsync(bool stopPmdAcc, bool refreshGattCache = false)
    {
        if (stopPmdAcc && IsConnected && _pmdCpChar is not null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var resp = await SendPmdCommandAsync(PmdProtocol.BuildStopCommand(PmdMeasurementType.Acc), "StopACC", stopCts.Token).ConfigureAwait(false);
                Log("PMD", $"Graceful Stop ACC response: {resp.Status}");
            }
            catch (Exception ex)
            {
                Log("PMD", $"Graceful Stop ACC warning: {ex.Message}");
            }
        }

        CloseGatt(refreshGattCache);
    }

    /// <summary>
    /// Closes the underlying BluetoothGatt connection cleanly, optionally invoking hidden
    /// BluetoothGatt.refresh() via reflection to clear Android's stale GATT cache.
    /// </summary>
    public void CloseGatt(bool refreshGattCache)
    {
        BluetoothGatt? gatt;
        lock (_sync)
        {
            _isConnected = false;
            gatt = _gatt;
            _gatt = null;
            _hrChar = null;
            _batteryChar = null;
            _pmdCpChar = null;
            _pmdDataChar = null;
            _previousAccTimestampNs = 0UL;
        }

        _queue.FailAllPending(new OperationCanceledException("BLE GATT closed."));

        if (gatt is not null)
        {
            if (refreshGattCache)
            {
                var refreshed = TryRefreshGattCache(gatt);
                Log("BLE", $"BluetoothGatt.refresh() invoked: {refreshed}");
            }

            try { gatt.Disconnect(); } catch { }
            try { gatt.Close(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CloseGatt(refreshGattCache: false);
        _queue.Dispose();
    }

    private async Task ConnectGattAsync(BluetoothDevice device, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _connectTcs = tcs;

        BluetoothGatt? gatt = device.ConnectGatt(_context, autoConnect: false, _callback, BluetoothTransports.Le);
        if (gatt is null)
            throw new InvalidOperationException("BluetoothDevice.ConnectGatt returned null.");

        lock (_sync) _gatt = gatt;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ConnectTimeout);

        using var reg = timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
                tcs.TrySetCanceled(ct);
            else
                tcs.TrySetException(new TimeoutException($"BLE connect timed out after {ConnectTimeout.TotalSeconds:F0}s."));
        });

        try
        {
            await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            CloseGatt(refreshGattCache: true);
            throw;
        }
        finally
        {
            lock (_sync) _connectTcs = null;
        }
    }

    private Task<int> RequestMtuAsync(int mtu, CancellationToken ct)
    {
        var gatt = _gatt ?? throw new InvalidOperationException("Not connected.");
        return _queue.EnqueueAsync<int>(
            $"RequestMtu({mtu})",
            tcs =>
            {
                lock (_sync) _mtuTcs = tcs;
                return gatt.RequestMtu(mtu);
            },
            DefaultGattTimeout,
            ct);
    }

    private Task<bool> DiscoverServicesAsync(CancellationToken ct)
    {
        var gatt = _gatt ?? throw new InvalidOperationException("Not connected.");
        return _queue.EnqueueAsync<bool>(
            "DiscoverServices",
            tcs =>
            {
                lock (_sync) _servicesTcs = tcs;
                return gatt.DiscoverServices();
            },
            TimeSpan.FromSeconds(10),
            ct);
    }

    private void ResolveCharacteristics()
    {
        var gatt = _gatt ?? throw new InvalidOperationException("Not connected.");

        var hrService = gatt.GetService(HeartRateServiceJavaUuid);
        _hrChar = hrService?.GetCharacteristic(HeartRateMeasurementJavaUuid);

        var basService = gatt.GetService(BatteryServiceJavaUuid);
        _batteryChar = basService?.GetCharacteristic(BatteryLevelJavaUuid);

        var pmdService = gatt.GetService(PmdServiceJavaUuid);
        _pmdCpChar = pmdService?.GetCharacteristic(PmdControlPointJavaUuid);
        _pmdDataChar = pmdService?.GetCharacteristic(PmdDataJavaUuid);
    }

    private Task<bool> SetCharacteristicNotificationAsync(
        BluetoothGattCharacteristic characteristic,
        byte[] cccdValue,
        string label,
        CancellationToken ct)
    {
        var gatt = _gatt ?? throw new InvalidOperationException("Not connected.");
        if (!gatt.SetCharacteristicNotification(characteristic, true))
            throw new InvalidOperationException($"SetCharacteristicNotification(true) failed for {label}.");

        var descriptor = characteristic.GetDescriptor(CccdJavaUuid)
            ?? throw new InvalidOperationException($"CCCD (0x2902) not found for {label}.");

        return _queue.EnqueueAsync<bool>(
            $"WriteCccd({label})",
            tcs =>
            {
                lock (_sync) _descriptorWriteTcs = tcs;
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                {
                    var code = gatt.WriteDescriptor(descriptor, cccdValue);
                    return code == (int)CurrentBluetoothStatusCodes.Success;
                }
                else
                {
#pragma warning disable CA1422
                    descriptor.SetValue(cccdValue);
                    return gatt.WriteDescriptor(descriptor);
#pragma warning restore CA1422
                }
            },
            DefaultGattTimeout,
            ct);
    }

    private async Task<PmdAccSettings> NegotiateAndStartAccAsync(RecordingConfig config, CancellationToken ct)
    {
        // Step 8a: Query supported settings via GetMeasurementSettings (0x01, 0x02)
        PmdAccSettings selected;
        try
        {
            var settingsResp = await SendPmdCommandAsync(
                PmdProtocol.BuildGetSettingsCommand(PmdMeasurementType.Acc),
                "GetAccSettings",
                ct).ConfigureAwait(false);

            if (settingsResp.IsSuccess)
            {
                var available = PmdProtocol.ParseAvailableSettings(settingsResp.Parameters);
                selected = PmdProtocol.SelectBestAccSettings(
                    available,
                    preferredSampleRateHz: config.AccSampleRateHz,
                    preferredResolutionBits: 16,
                    preferredRangeG: config.AccRangeG);

                Log("PMD", $"Supported ACC rates=[{string.Join(',', available.SampleRates)}], res=[{string.Join(',', available.Resolutions)}], ranges=[{string.Join(',', available.Ranges)}] -> selected {selected.SampleRateHz}Hz/{selected.ResolutionBits}bit/{selected.RangeG}G");
            }
            else
            {
                Log("PMD", $"GetAccSettings returned {settingsResp.Status}; falling back to {config.AccSampleRateHz}Hz/16bit/{config.AccRangeG}G");
                selected = new PmdAccSettings(config.AccSampleRateHz, 16, config.AccRangeG);
            }
        }
        catch (Exception ex)
        {
            Log("PMD", $"GetAccSettings failed ({ex.Message}); falling back to {config.AccSampleRateHz}Hz/16bit/{config.AccRangeG}G");
            selected = new PmdAccSettings(config.AccSampleRateHz, 16, config.AccRangeG);
        }

        // Step 8b: Send Start ACC command
        var startCmd = PmdProtocol.BuildStartAccCommand(selected);
        var startResp = await SendPmdCommandAsync(startCmd, "StartACC", ct).ConfigureAwait(false);

        // Step 8c: Stuck-PMD Recovery — if ALREADY_IN_STATE (0x06) or error, Stop ACC -> wait -> retry Start ACC
        if (!startResp.IsSuccess)
        {
            Log("PMD", $"Start ACC failed with {startResp.Status} — executing Stuck-PMD recovery (Stop ACC -> Retry Start)...");
            try
            {
                var stopResp = await SendPmdCommandAsync(
                    PmdProtocol.BuildStopCommand(PmdMeasurementType.Acc),
                    "RecoveryStopACC",
                    ct).ConfigureAwait(false);
                Log("PMD", $"Recovery Stop ACC response: {stopResp.Status}");
            }
            catch (Exception ex)
            {
                Log("PMD", $"Recovery Stop ACC warning: {ex.Message}");
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
            startResp = await SendPmdCommandAsync(startCmd, "RetryStartACC", ct).ConfigureAwait(false);

            if (!startResp.IsSuccess)
                throw new InvalidOperationException($"PMD Start ACC failed even after Stop+Retry recovery: {startResp.Status}");
        }

        var factor = PmdProtocol.ParseStartResponseFactor(startResp.Parameters);
        var finalSettings = selected with { Factor = factor };
        Log("PMD", $"ACC stream started ({finalSettings.SampleRateHz}Hz, {finalSettings.ResolutionBits}-bit, {finalSettings.RangeG}G, factor={finalSettings.Factor}).");
        return finalSettings;
    }

    private async Task<PmdControlResponse> SendPmdCommandAsync(byte[] command, string label, CancellationToken ct)
    {
        var gatt = _gatt ?? throw new InvalidOperationException("Not connected.");
        var cpChar = _pmdCpChar ?? throw new InvalidOperationException("PMD Control Point characteristic unavailable.");

        var indTcs = new TaskCompletionSource<PmdControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _pmdResponseTcs = indTcs;

        try
        {
            await _queue.EnqueueAsync<bool>(
                $"WritePmdCp({label})",
                tcs =>
                {
                    lock (_sync) _charWriteTcs = tcs;
                    if (OperatingSystem.IsAndroidVersionAtLeast(33))
                    {
                        var code = gatt.WriteCharacteristic(cpChar, command, (int)GattWriteType.Default);
                        return code == (int)CurrentBluetoothStatusCodes.Success;
                    }
                    else
                    {
#pragma warning disable CA1422
                        cpChar.WriteType = GattWriteType.Default;
                        cpChar.SetValue(command);
                        return gatt.WriteCharacteristic(cpChar);
#pragma warning restore CA1422
                    }
                },
                DefaultGattTimeout,
                ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(PmdIndicationTimeout);
            using var reg = timeoutCts.Token.Register(() =>
            {
                if (ct.IsCancellationRequested)
                    indTcs.TrySetCanceled(ct);
                else
                    indTcs.TrySetException(new TimeoutException($"Timed out waiting for PMD Control Point indication for '{label}'."));
            });

            return await indTcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pmdResponseTcs, indTcs))
                    _pmdResponseTcs = null;
            }
        }
    }

    private async Task EnsureBondedAsync(BluetoothDevice device, CancellationToken ct)
    {
        if (device.BondState == Bond.Bonded)
            return;

        Log("BLE", $"Polar H10 PMD requires encrypted link (bondState={device.BondState}). Initiating one-time pairing — tap 'Pair' on Android prompt...");
        StatusChanged?.Invoke("Tap 'Pair' on Android Bluetooth prompt...");

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawBonding = device.BondState == Bond.Bonding;

        using var receiver = new BondStateReceiver(device.Address ?? string.Empty, newState =>
        {
            Log("BLE", $"Bond state changed: {newState}");
            if (newState == Bond.Bonding)
            {
                sawBonding = true;
            }
            else if (newState == Bond.Bonded)
            {
                tcs.TrySetResult(true);
            }
            else if (newState == Bond.None && sawBonding)
            {
                tcs.TrySetException(new InvalidOperationException("Bluetooth pairing was declined or failed."));
            }
        });

        using var filter = new IntentFilter(BluetoothDevice.ActionBondStateChanged);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            _context.RegisterReceiver(receiver, filter, ReceiverFlags.Exported);
        else
            _context.RegisterReceiver(receiver, filter);

        try
        {
            if (device.BondState == Bond.None)
            {
                var started = device.CreateBond();
                Log("BLE", $"BluetoothDevice.CreateBond() started={started}");
                if (!started)
                    throw new InvalidOperationException("Android refused to start Bluetooth pairing (CreateBond returned false).");
                sawBonding = true;
            }
            else if (device.BondState == Bond.Bonded)
            {
                return;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(BondingTimeout);
            using var reg = timeoutCts.Token.Register(() =>
            {
                if (ct.IsCancellationRequested)
                    tcs.TrySetCanceled(ct);
                else
                    tcs.TrySetException(new TimeoutException($"Timed out waiting {BondingTimeout.TotalSeconds:F0}s for Bluetooth pairing confirmation."));
            });

            await tcs.Task.ConfigureAwait(false);
            Log("BLE", "Polar H10 paired (BOND_BONDED) successfully.");
            StatusChanged?.Invoke("Paired — starting streams...");
        }
        finally
        {
            try { _context.UnregisterReceiver(receiver); } catch { }
        }
    }

    private static bool TryRefreshGattCache(BluetoothGatt gatt)
    {
        try
        {
            var refreshMethod = gatt.Class.GetMethod("refresh");
            if (refreshMethod is not null)
            {
                var result = refreshMethod.Invoke(gatt);
                return result is Java.Lang.Boolean jb && jb.BooleanValue();
            }
        }
        catch
        {
            // Hidden API may be blocked on some OEM ROMs; non-fatal.
        }

        return false;
    }

    private void HandleCharacteristicValue(BluetoothGattCharacteristic characteristic, byte[]? value)
    {
        if (value is null || value.Length == 0)
            return;

        var uuid = characteristic.Uuid;
        if (uuid is null)
            return;

        var utcNow = DateTime.UtcNow;
        var localNow = utcNow.ToLocalTime();

        if (uuid.Equals(HeartRateMeasurementJavaUuid))
        {
            if (HrMeasurementParser.TryParse(value, localNow, out var packet) && packet is not null)
                HrMeasurementReceived?.Invoke(packet, utcNow);
            return;
        }

        if (uuid.Equals(PmdControlPointJavaUuid))
        {
            try
            {
                if (value[0] == BleConstants.PmdControlPointResponseHeader)
                {
                    var resp = PmdProtocol.ParseControlResponse(value);
                    TaskCompletionSource<PmdControlResponse>? pending;
                    lock (_sync) pending = _pmdResponseTcs;
                    pending?.TrySetResult(resp);
                }
                else
                {
                    Log("PMD", $"Control Point event: {BitConverter.ToString(value)}");
                }
            }
            catch (Exception ex)
            {
                Log("PMD", $"Failed parsing PMD CP indication: {ex.Message}");
            }
            return;
        }

        if (uuid.Equals(PmdDataJavaUuid))
        {
            try
            {
                PmdAccSettings settings;
                ulong prevTs;
                lock (_sync)
                {
                    settings = _activeAccSettings;
                    prevTs = _previousAccTimestampNs;
                }

                var accPacket = PmdProtocol.ParseAccDataPacket(
                    value,
                    localNow,
                    settings.SampleRateHz,
                    prevTs,
                    settings.Factor);

                lock (_sync)
                {
                    _previousAccTimestampNs = accPacket.FrameTimestampNs;
                }

                AccDataReceived?.Invoke(accPacket, utcNow);
            }
            catch (Exception ex)
            {
                Log("PMD", $"Failed parsing PMD ACC frame: {ex.Message}");
            }
        }
    }

    private void Log(string category, string message) => _log?.Log(category, message);

    private sealed class BondStateReceiver(string targetAddress, Action<Bond> onBondStateChanged) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action != BluetoothDevice.ActionBondStateChanged)
                return;

            BluetoothDevice? dev;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                dev = intent.GetParcelableExtra(BluetoothDevice.ExtraDevice, Java.Lang.Class.FromType(typeof(BluetoothDevice))) as BluetoothDevice;
            else
            {
#pragma warning disable CA1422
                dev = intent.GetParcelableExtra(BluetoothDevice.ExtraDevice) as BluetoothDevice;
#pragma warning restore CA1422
            }

            if (dev is null || !string.Equals(dev.Address, targetAddress, StringComparison.OrdinalIgnoreCase))
                return;

            var stateInt = intent.GetIntExtra(BluetoothDevice.ExtraBondState, (int)Bond.None);
            onBondStateChanged((Bond)stateInt);
        }
    }

    private sealed class GattCallback(PolarBleClient owner) : BluetoothGattCallback
    {
        public override void OnConnectionStateChange(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (newState == ProfileState.Connected && status == GattStatus.Success)
            {
                TaskCompletionSource<bool>? connectTcs;
                lock (owner._sync)
                {
                    owner._isConnected = true;
                    connectTcs = owner._connectTcs;
                }
                connectTcs?.TrySetResult(true);
                return;
            }

            if (newState == ProfileState.Disconnected || status != GattStatus.Success)
            {
                bool wasConnected;
                TaskCompletionSource<bool>? connectTcs;
                TaskCompletionSource<PmdControlResponse>? pmdTcs;

                lock (owner._sync)
                {
                    wasConnected = owner._isConnected;
                    owner._isConnected = false;
                    connectTcs = owner._connectTcs;
                    pmdTcs = owner._pmdResponseTcs;
                }

                var statusInt = (int)status;
                var err = new IOException($"BLE disconnected (gattStatus={statusInt} / {status}, newState={newState}).");
                connectTcs?.TrySetException(err);
                pmdTcs?.TrySetException(err);
                owner._queue.FailAllPending(err);

                if (wasConnected)
                {
                    owner.Log("BLE", $"Unexpected disconnect (gattStatus={statusInt} / {status}).");
                    owner.Disconnected?.Invoke(statusInt);
                }
            }
        }

        public override void OnMtuChanged(BluetoothGatt? gatt, int mtu, GattStatus status)
        {
            TaskCompletionSource<int>? tcs;
            lock (owner._sync) { tcs = owner._mtuTcs; owner._mtuTcs = null; }
            if (status == GattStatus.Success)
                tcs?.TrySetResult(mtu);
            else
                tcs?.TrySetException(new IOException($"OnMtuChanged failed: {status} (mtu={mtu})"));
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, GattStatus status)
        {
            TaskCompletionSource<bool>? tcs;
            lock (owner._sync) { tcs = owner._servicesTcs; owner._servicesTcs = null; }
            if (status == GattStatus.Success)
                tcs?.TrySetResult(true);
            else
                tcs?.TrySetException(new IOException($"OnServicesDiscovered failed: {status}"));
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, GattStatus status)
        {
            TaskCompletionSource<bool>? tcs;
            lock (owner._sync) { tcs = owner._descriptorWriteTcs; owner._descriptorWriteTcs = null; }
            if (status == GattStatus.Success)
                tcs?.TrySetResult(true);
            else
                tcs?.TrySetException(new IOException($"OnDescriptorWrite failed: {status}"));
        }

        public override void OnCharacteristicWrite(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            TaskCompletionSource<bool>? tcs;
            lock (owner._sync) { tcs = owner._charWriteTcs; owner._charWriteTcs = null; }
            if (status == GattStatus.Success)
                tcs?.TrySetResult(true);
            else
                tcs?.TrySetException(new IOException($"OnCharacteristicWrite failed: {status}"));
        }

        // Android 13+ (API 33+)
        public override void OnCharacteristicRead(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value, GattStatus status)
        {
            CompleteCharacteristicRead(value, status);
        }

        // Legacy Android < 13
#pragma warning disable CA1422
        public override void OnCharacteristicRead(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                return;
            CompleteCharacteristicRead(characteristic?.GetValue() ?? [], status);
        }
#pragma warning restore CA1422

        private void CompleteCharacteristicRead(byte[] value, GattStatus status)
        {
            TaskCompletionSource<byte[]>? tcs;
            lock (owner._sync) { tcs = owner._charReadTcs; owner._charReadTcs = null; }
            if (status == GattStatus.Success)
                tcs?.TrySetResult(value);
            else
                tcs?.TrySetException(new IOException($"OnCharacteristicRead failed: {status}"));
        }

        // Android 13+ (API 33+)
        public override void OnCharacteristicChanged(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value)
        {
            owner.HandleCharacteristicValue(characteristic, value);
        }

        // Legacy Android < 13
#pragma warning disable CA1422
        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) || characteristic is null)
                return;
            owner.HandleCharacteristicValue(characteristic, characteristic.GetValue());
        }
#pragma warning restore CA1422

        public override void OnReadRemoteRssi(BluetoothGatt? gatt, int rssi, GattStatus status)
        {
            TaskCompletionSource<int>? tcs;
            lock (owner._sync) { tcs = owner._rssiTcs; owner._rssiTcs = null; }
            if (status == GattStatus.Success)
                tcs?.TrySetResult(rssi);
            else
                tcs?.TrySetException(new IOException($"OnReadRemoteRssi failed: {status}"));
        }
    }
}

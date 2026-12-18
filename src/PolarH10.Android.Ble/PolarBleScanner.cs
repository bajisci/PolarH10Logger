using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.OS;
using PolarH10.Protocol;
using PolarH10.Protocol.Models;

namespace PolarH10.Android.Ble;

/// <summary>
/// Scans for nearby Polar H10 BLE chest straps, filtering by "Polar H10*" name prefix
/// and reporting live RSSI values sorted by strongest signal.
/// </summary>
public sealed class PolarBleScanner : IDisposable
{
    private readonly Context _context;
    private readonly object _sync = new();
    private readonly Dictionary<string, DiscoveredPolarDevice> _devices = new(StringComparer.OrdinalIgnoreCase);

    private BluetoothLeScanner? _scanner;
    private InnerScanCallback? _callback;
    private bool _isScanning;

    public PolarBleScanner(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public bool IsScanning
    {
        get { lock (_sync) return _isScanning; }
    }

    public event Action<IReadOnlyList<DiscoveredPolarDevice>>? DevicesUpdated;
    public event Action<string>? ScanFailed;

    public IReadOnlyList<DiscoveredPolarDevice> GetDiscoveredDevices()
    {
        lock (_sync)
        {
            return _devices.Values
                .OrderByDescending(d => d.RssiDbm)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public bool StartScan()
    {
        lock (_sync)
        {
            if (_isScanning)
                return true;

            var manager = _context.GetSystemService(Context.BluetoothService) as BluetoothManager;
            var adapter = manager?.Adapter;
            if (adapter is null || !adapter.IsEnabled)
            {
                ScanFailed?.Invoke("Bluetooth is disabled. Please enable Bluetooth and try again.");
                return false;
            }

            var scanner = adapter.BluetoothLeScanner;
            if (scanner is null)
            {
                ScanFailed?.Invoke("BLE scanner is unavailable on this device.");
                return false;
            }

            _devices.Clear();
            _scanner = scanner;
            _callback = new InnerScanCallback(this);

            using var settingsBuilder = new ScanSettings.Builder();
            settingsBuilder.SetScanMode(global::Android.Bluetooth.LE.ScanMode.LowLatency);
            var settings = settingsBuilder.Build();

            try
            {
                scanner.StartScan(null, settings, _callback);
                _isScanning = true;
                return true;
            }
            catch (Exception ex)
            {
                _callback = null;
                _scanner = null;
                ScanFailed?.Invoke($"Failed to start BLE scan: {ex.Message}");
                return false;
            }
        }
    }

    public void StopScan()
    {
        BluetoothLeScanner? scanner;
        InnerScanCallback? callback;

        lock (_sync)
        {
            if (!_isScanning)
                return;

            _isScanning = false;
            scanner = _scanner;
            callback = _callback;
            _scanner = null;
            _callback = null;
        }

        if (scanner is not null && callback is not null)
        {
            try { scanner.StopScan(callback); } catch { }
        }
    }

    private void HandleScanResult(ScanResult? result)
    {
        var device = result?.Device;
        if (device is null || string.IsNullOrWhiteSpace(device.Address))
            return;

        var name = result?.ScanRecord?.DeviceName ?? device.Name;
        if (string.IsNullOrWhiteSpace(name))
            return;

        if (!name.StartsWith("Polar H10", StringComparison.OrdinalIgnoreCase))
            return;

        var discovered = new DiscoveredPolarDevice(
            device.Address,
            name.Trim(),
            BleConstants.ExtractDeviceId(name, device.Address),
            result!.Rssi,
            DateTime.UtcNow);

        IReadOnlyList<DiscoveredPolarDevice> snapshot;
        lock (_sync)
        {
            _devices[discovered.Address] = discovered;
            snapshot = _devices.Values
                .OrderByDescending(d => d.RssiDbm)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        DevicesUpdated?.Invoke(snapshot);
    }

    private void HandleScanFailed(ScanFailure errorCode)
    {
        StopScan();
        ScanFailed?.Invoke($"BLE scan failed (code {errorCode}).");
    }

    public void Dispose()
    {
        StopScan();
    }

    private sealed class InnerScanCallback(PolarBleScanner owner) : ScanCallback
    {
        public override void OnScanResult(ScanCallbackType callbackType, ScanResult? result)
        {
            owner.HandleScanResult(result);
        }

        public override void OnBatchScanResults(IList<ScanResult>? results)
        {
            if (results is null)
                return;

            foreach (var r in results)
                owner.HandleScanResult(r);
        }

        public override void OnScanFailed(ScanFailure errorCode)
        {
            owner.HandleScanFailed(errorCode);
        }
    }
}

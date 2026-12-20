using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;

namespace PlayRemote.Ble;

/// <summary>用 WinRT 連上已配對的 PlayRemote，找出 ATVV 與電量特徵值（取代 Python 版的 bleak）。</summary>
internal sealed class BleRemote : IDisposable
{
    private readonly BluetoothLEDevice _device;
    private GattSession? _session;
    private readonly List<GattDeviceService> _services = [];
    private readonly Dictionary<Guid, GattCharacteristic> _chars = [];
    private readonly List<(GattCharacteristic ch, TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> h)> _subs = [];

    private BleRemote(BluetoothLEDevice device) => _device = device;

    public bool IsConnected => _device.ConnectionStatus == BluetoothConnectionStatus.Connected;

    public GattCharacteristic? Find(Guid uuid) => _chars.GetValueOrDefault(uuid);

    /// <summary>列出已配對的 BLE 裝置，回傳名稱相符者的藍牙位址。</summary>
    public static async Task<ulong?> FindPairedAddressAsync(string name)
    {
        var selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
        var infos = await DeviceInformation.FindAllAsync(selector);
        foreach (var info in infos)
        {
            if (!(info.Name ?? "").Contains(name, StringComparison.OrdinalIgnoreCase)) continue;
            using var dev = await BluetoothLEDevice.FromIdAsync(info.Id);
            if (dev != null) return dev.BluetoothAddress;
        }
        return null;
    }

    public static string FormatAddress(ulong a) =>
        string.Join(":", Enumerable.Range(0, 6).Reverse().Select(i => ((a >> (8 * i)) & 0xFF).ToString("X2")));

    public static bool TryParseAddress(string s, out ulong addr)
    {
        addr = 0;
        var hex = s.Replace(":", "").Replace("-", "").Trim();
        return hex.Length == 12 && ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out addr);
    }

    /// <summary>
    /// 連線並讀取 GATT 服務（不使用快取：前一個程序被強制結束時 WinRT 可能留下不完整的服務快取）。
    /// 遙控器休眠時會一直等到它醒來或逾時。
    /// </summary>
    public static async Task<BleRemote> ConnectAsync(ulong address, TimeSpan timeout, CancellationToken ct)
    {
        var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct)
                  ?? throw new IOException("找不到這個藍牙裝置（尚未配對？）");
        var r = new BleRemote(dev);
        try
        {
            r._session = await GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId).AsTask(ct);
            r._session.MaintainConnection = true;
            var res = await dev.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct).WaitAsync(timeout, ct);
            if (res.Status != GattCommunicationStatus.Success)
                throw new IOException($"讀取 GATT 服務失敗: {res.Status}");
            foreach (var svc in res.Services)
            {
                r._services.Add(svc);
                try
                {
                    var cr = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                    if (cr.Status != GattCommunicationStatus.Success) continue;      // HID 服務會被系統擋，略過
                    foreach (var ch in cr.Characteristics)
                        r._chars.TryAdd(ch.Uuid, ch);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // 存取被拒的服務，略過
                }
            }
            foreach (var need in new[] { AtvvMic.AtvvTx, AtvvMic.AtvvRx, AtvvMic.AtvvCtl })
                if (!r._chars.ContainsKey(need))
                    throw new IOException($"Characteristic not found: {need}");
            return r;
        }
        catch
        {
            r.Dispose();
            throw;
        }
    }

    public async Task SubscribeAsync(GattCharacteristic ch, Action<byte[]> handler)
    {
        TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> h =
            (_, args) => handler(args.CharacteristicValue.ToArray());
        ch.ValueChanged += h;
        _subs.Add((ch, h));
        var st = await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify);
        if (st != GattCommunicationStatus.Success)
            throw new IOException($"訂閱 {ch.Uuid} 失敗: {st}");
    }

    public async Task WriteWithoutResponseAsync(GattCharacteristic ch, byte[] data)
    {
        var st = await ch.WriteValueAsync(data.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        if (st != GattCommunicationStatus.Success)
            throw new IOException($"寫入 {ch.Uuid} 失敗: {st}");
    }

    public async Task<byte[]> ReadAsync(GattCharacteristic ch)
    {
        var r = await ch.ReadValueAsync(BluetoothCacheMode.Uncached);
        if (r.Status != GattCommunicationStatus.Success)
            throw new IOException($"讀取 {ch.Uuid} 失敗: {r.Status}");
        return r.Value.ToArray();
    }

    public void Dispose()
    {
        foreach (var (ch, h) in _subs)
        {
            try { ch.ValueChanged -= h; } catch { /* 忽略 */ }
        }
        _subs.Clear();
        foreach (var s in _services)
        {
            try { s.Dispose(); } catch { /* 忽略 */ }
        }
        _services.Clear();
        _chars.Clear();
        try { _session?.Dispose(); } catch { /* 忽略 */ }
        _session = null;
        try { _device.Dispose(); } catch { /* 忽略 */ }
    }
}

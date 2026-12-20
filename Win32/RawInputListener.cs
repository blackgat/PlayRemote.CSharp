using System.Runtime.InteropServices;
using PlayRemote.Core;

namespace PlayRemote.Win32;

/// <summary>遙控器送來的一個事件。</summary>
/// <param name="Kind">"key"（鍵盤或 Consumer 按鍵）/ "wheel" / "move" / "hid"</param>
/// <param name="Name">鍵名（up, ok, 1…），wheel: wheel_up / wheel_down，未知鍵: scanXX / consumerXXX</param>
/// <param name="Down">按下 true / 放開 false（wheel / move 固定 true）</param>
/// <param name="VKey">可用來擋鍵的虛擬鍵碼（0 = 不知道）</param>
/// <param name="FromRemote">false = 其他鍵盤的事件（只在 VK 落在 ForeignVks 時才回報，給 KeyBlocker 補送用）</param>
public sealed record RemoteEvent(string Kind, string Name, bool Down, int VKey = 0, string Detail = "", bool FromRemote = true);

/// <summary>PlayRemote 的實體鍵對照（NOTES.md 對照表）。</summary>
public static class KeyNames
{
    public static readonly Dictionary<(int scan, bool e0), string> ByScan = new()
    {
        [(0x48, true)] = "up", [(0x50, true)] = "down", [(0x4B, true)] = "left", [(0x4D, true)] = "right",
        [(0x02, false)] = "1", [(0x03, false)] = "2", [(0x04, false)] = "3", [(0x05, false)] = "4", [(0x06, false)] = "5",
        [(0x07, false)] = "6", [(0x08, false)] = "7", [(0x09, false)] = "8", [(0x0A, false)] = "9", [(0x0B, false)] = "0",
        [(0x0E, false)] = "backspace", [(0x1C, false)] = "enter", [(0x01, false)] = "esc",
    };

    public static readonly Dictionary<int, string> ByConsumer = new()
    {
        [0x41] = "ok", [0x224] = "back", [0x223] = "home", [0x40] = "menu", [0x30] = "power",
        [0xE9] = "volume_up", [0xEA] = "volume_down", [0xE2] = "mute", [0xCD] = "play_pause",
    };

    /// <summary>Consumer 鍵被 Windows 翻譯成的虛擬鍵（要擋的時候用）。實測: ok → Enter。其餘是常見對應，未逐一驗證。</summary>
    public static readonly Dictionary<int, int> ConsumerToVk = new()
    {
        [0x41] = 0x0D, [0x224] = 0xA6, [0x223] = 0xAC, [0x40] = 0x5D, [0xE9] = 0xAF, [0xEA] = 0xAE, [0xE2] = 0xAD, [0xCD] = 0xB3,
    };

    public static readonly Dictionary<string, int> NameToVk = BuildNameToVk();

    private static Dictionary<string, int> BuildNameToVk()
    {
        var d = new Dictionary<string, int>
        {
            ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
            ["backspace"] = 0x08, ["enter"] = 0x0D, ["esc"] = 0x1B,
        };
        for (int i = 0; i < 10; i++) d[i.ToString()] = 0x30 + i;
        foreach (var (usage, name) in ByConsumer)
            if (ConsumerToVk.TryGetValue(usage, out var vk)) d[name] = vk;
        return d;
    }

    private static readonly Dictionary<int, string> ConsumerLabel = new()
    {
        [0x30] = "Power", [0x40] = "Menu", [0x41] = "MenuPick", [0x42] = "MenuUp", [0x43] = "MenuDown", [0x44] = "MenuLeft",
        [0x45] = "MenuRight", [0x46] = "MenuEscape", [0x9C] = "ChannelUp", [0x9D] = "ChannelDown", [0xB0] = "Play",
        [0xB1] = "Pause", [0xB2] = "Record", [0xB3] = "FastForward", [0xB4] = "Rewind", [0xB5] = "NextTrack",
        [0xB6] = "PrevTrack", [0xB7] = "Stop", [0xB8] = "Eject", [0xCD] = "PlayPause", [0xCF] = "VoiceCommand",
        [0xE2] = "Mute", [0xE9] = "VolumeUp", [0xEA] = "VolumeDown", [0x183] = "MediaSelect", [0x184] = "WordProcessor",
        [0x18A] = "Email", [0x192] = "Calculator", [0x194] = "MyComputer", [0x221] = "Search", [0x223] = "Home",
        [0x224] = "Back", [0x225] = "Forward", [0x226] = "Stop", [0x227] = "Refresh", [0x22A] = "Bookmarks",
    };

    public static string? ConsumerName(int usage) => ConsumerLabel.GetValueOrDefault(usage);
}

/// <summary>收 Raw Input，只把裝置名稱含 vidTag 的事件交給 onEvent。必須在 LoopThread 上使用。</summary>
internal sealed class RawInputListener
{
    private static readonly (ushort page, ushort usage)[] Targets =
        [(0x01, 0x06), (0x01, 0x02), (0x0C, 0x01), (0x01, 0x05), (0x01, 0x04), (0x01, 0x80)];
    private static readonly Dictionary<int, string> PageName = new()
    {
        [0x01] = "GenericDesktop", [0x07] = "Keyboard", [0x08] = "LED", [0x09] = "Button", [0x0C] = "Consumer",
    };
    private static readonly int HeaderSize = 8 + 2 * IntPtr.Size;     // RAWINPUTHEADER

    private readonly Action<RemoteEvent> _onEvent;
    private readonly Action<string, string>? _onRaw;
    private readonly string _vidTag;
    private readonly HashSet<IntPtr> _foreign = [];
    private readonly Dictionary<IntPtr, IntPtr> _ppCache = [];          // hDevice → preparsed data (HGlobal)
    private readonly Dictionary<IntPtr, HashSet<int>> _consumerDown = [];
    private IntPtr _hwnd;

    public Dictionary<IntPtr, (string label, string name)> Devices { get; private set; } = [];

    /// <summary>其他鍵盤按到這些 VK 時也要回報（KeyBlocker 要補送）。</summary>
    public HashSet<int> ForeignVks { get; set; } = [];

    public RawInputListener(Action<RemoteEvent> onEvent, string vidTag = "VID&012D01", Action<string, string>? onRaw = null)
    {
        _onEvent = onEvent;
        _onRaw = onRaw;
        _vidTag = vidTag.ToUpperInvariant();
    }

    private static string Label(string name, uint type)
    {
        var up = name.ToUpperInvariant();
        var idx = up.IndexOf("&COL", StringComparison.Ordinal);
        var col = idx >= 0 && idx + 6 <= up.Length ? up.Substring(idx + 4, 2) : "??";
        var t = type switch { Native.RIM_TYPEMOUSE => "mouse", Native.RIM_TYPEKEYBOARD => "keyboard", Native.RIM_TYPEHID => "hid", _ => type.ToString() };
        return $"col{col}/{t}";
    }

    private static string DeviceName(IntPtr hDevice)
    {
        uint size = 0;
        Native.GetRawInputDeviceInfoW(hDevice, Native.RIDI_DEVICENAME, IntPtr.Zero, ref size);
        if (size == 0) return "";
        var buf = Marshal.AllocHGlobal((int)(size + 1) * 2);
        try
        {
            if (Native.GetRawInputDeviceInfoW(hDevice, Native.RIDI_DEVICENAME, buf, ref size) == uint.MaxValue) return "";
            return Marshal.PtrToStringUni(buf) ?? "";
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public Dictionary<IntPtr, (string label, string name)> ListDevices()
    {
        uint n = 0;
        uint itemSize = (uint)Marshal.SizeOf<Native.RAWINPUTDEVICELIST>();
        Native.GetRawInputDeviceList(IntPtr.Zero, ref n, itemSize);
        var arr = new Native.RAWINPUTDEVICELIST[n];
        if (n > 0) n = Native.GetRawInputDeviceList(arr, ref n, itemSize);
        var found = new List<(IntPtr h, string label, string name)>();
        for (int i = 0; i < (int)Math.Min(n, (uint)arr.Length); i++)
        {
            var name = DeviceName(arr[i].hDevice);
            if (name.ToUpperInvariant().Contains(_vidTag))
                found.Add((arr[i].hDevice, Label(name, arr[i].dwType), name));
        }
        Devices = found.OrderBy(d => d.label, StringComparer.Ordinal).ToDictionary(d => d.h, d => (d.label, d.name));
        return Devices;
    }

    private IntPtr Preparsed(IntPtr hDevice)
    {
        if (_ppCache.TryGetValue(hDevice, out var pp)) return pp;
        uint size = 0;
        Native.GetRawInputDeviceInfoW(hDevice, Native.RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
        pp = IntPtr.Zero;
        if (size > 0)
        {
            pp = Marshal.AllocHGlobal((int)size);
            if (Native.GetRawInputDeviceInfoW(hDevice, Native.RIDI_PREPARSEDDATA, pp, ref size) == uint.MaxValue)
            {
                Marshal.FreeHGlobal(pp);
                pp = IntPtr.Zero;
            }
        }
        _ppCache[hDevice] = pp;
        return pp;
    }

    public void Start(IntPtr hwnd)
    {
        _hwnd = hwnd;
        var rids = Targets.Select(t => new Native.RAWINPUTDEVICE
        {
            usUsagePage = t.page, usUsage = t.usage, dwFlags = Native.RIDEV_INPUTSINK, hwndTarget = hwnd,
        }).ToArray();
        if (!Native.RegisterRawInputDevices(rids, (uint)rids.Length, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>()))
            throw new InvalidOperationException($"RegisterRawInputDevices 失敗: {Marshal.GetLastWin32Error()}");
        ListDevices();
    }

    public void Stop()
    {
        if (_hwnd != IntPtr.Zero)
        {
            var rids = Targets.Select(t => new Native.RAWINPUTDEVICE
            {
                usUsagePage = t.page, usUsage = t.usage, dwFlags = Native.RIDEV_REMOVE, hwndTarget = IntPtr.Zero,
            }).ToArray();
            Native.RegisterRawInputDevices(rids, (uint)rids.Length, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>());
            _hwnd = IntPtr.Zero;
        }
        foreach (var pp in _ppCache.Values)
            if (pp != IntPtr.Zero) Marshal.FreeHGlobal(pp);
        _ppCache.Clear();
    }

    /// <summary>WM_INPUT 處理（LoopThread 呼叫）。</summary>
    public void OnInput(IntPtr lParam)
    {
        uint size = 0;
        Native.GetRawInputData(lParam, Native.RID_INPUT, IntPtr.Zero, ref size, (uint)HeaderSize);
        if (size == 0) return;
        var mem = Marshal.AllocHGlobal((int)size);
        try
        {
            if (Native.GetRawInputData(lParam, Native.RID_INPUT, mem, ref size, (uint)HeaderSize) == uint.MaxValue) return;
            var buf = new byte[size];
            Marshal.Copy(mem, buf, 0, (int)size);
            Handle(buf);
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static ushort U16(byte[] b, int o) => BitConverter.ToUInt16(b, o);
    private static uint U32(byte[] b, int o) => BitConverter.ToUInt32(b, o);

    private void ForeignKey(byte[] buf, int off)
    {
        int makeCode = U16(buf, off), flags = U16(buf, off + 2), vkey = U16(buf, off + 6);
        if (ForeignVks.Contains(vkey))
        {
            bool down = (flags & 1) == 0;
            _onEvent(new RemoteEvent("key", $"vk{vkey:X2}", down, vkey,
                $"foreign scan=0x{makeCode:X2} vkey=0x{vkey:X2}", FromRemote: false));
        }
    }

    private void Handle(byte[] buf)
    {
        uint type = U32(buf, 0);
        IntPtr hDevice = IntPtr.Size == 8 ? (IntPtr)BitConverter.ToInt64(buf, 8) : (IntPtr)BitConverter.ToInt32(buf, 8);
        int off = HeaderSize;

        if (!Devices.ContainsKey(hDevice))
        {
            if (_foreign.Contains(hDevice) || type != Native.RIM_TYPEKEYBOARD)
            {
                if (type == Native.RIM_TYPEKEYBOARD) ForeignKey(buf, off);
                return;
            }
            var devName = hDevice != IntPtr.Zero ? DeviceName(hDevice) : "";
            if (!devName.ToUpperInvariant().Contains(_vidTag))
            {
                _foreign.Add(hDevice);
                ForeignKey(buf, off);
                return;
            }
            Devices[hDevice] = (Label(devName, type), devName);
        }
        var label = Devices[hDevice].label;

        if (type == Native.RIM_TYPEKEYBOARD)
        {
            int makeCode = U16(buf, off), flags = U16(buf, off + 2), vkey = U16(buf, off + 6);
            uint message = U32(buf, off + 8);
            bool down = (flags & 1) == 0;
            bool e0 = (flags & 2) != 0;
            var name = KeyNames.ByScan.GetValueOrDefault((makeCode, e0), $"scan{makeCode:X2}{(e0 ? "e0" : "")}");
            var detail = $"{(down ? "down" : "up  ")} scan=0x{makeCode:X2}{(e0 ? " E0" : "")} vkey=0x{vkey:X2} msg=0x{message:X3}";
            _onRaw?.Invoke(label, detail);
            _onEvent(new RemoteEvent("key", name, down, vkey, detail));
        }
        else if (type == Native.RIM_TYPEMOUSE)
        {
            ushort usFlags = U16(buf, off);
            ushort btnFlags = U16(buf, off + 4);
            short btnData = BitConverter.ToInt16(buf, off + 6);
            int dx = BitConverter.ToInt32(buf, off + 12), dy = BitConverter.ToInt32(buf, off + 16);
            var detail = $"flags=0x{usFlags:X2} btnFlags=0x{btnFlags:X4} btnData={btnData} dx={dx} dy={dy}";
            _onRaw?.Invoke(label, detail);
            if ((btnFlags & Native.RI_MOUSE_WHEEL) != 0)
                _onEvent(new RemoteEvent("wheel", btnData > 0 ? "wheel_up" : "wheel_down", true, 0, detail));
            else if (dx != 0 || dy != 0)
                _onEvent(new RemoteEvent("move", "move", true, 0, detail));
        }
        else
        {
            uint sizeHid = U32(buf, off), count = U32(buf, off + 4);
            int dataOff = off + 8;
            var pp = Preparsed(hDevice);
            for (int i = 0; i < count; i++)
            {
                int start = dataOff + (int)(i * sizeHid);
                if (start + sizeHid > buf.Length) break;
                var rep = buf.AsSpan(start, (int)sizeHid).ToArray();
                var hex = Convert.ToHexString(rep);
                if (pp == IntPtr.Zero)
                {
                    _onRaw?.Invoke(label, $"report={hex} (no preparsed data)");
                    continue;
                }
                var (usages, text) = DecodeHidReport(pp, rep);
                _onRaw?.Invoke(label, $"report={hex}  {text}");
                var nowDown = usages.Where(u => u.page == 0x0C).Select(u => u.usage).ToHashSet();
                var wasDown = _consumerDown.GetValueOrDefault(hDevice) ?? [];
                foreach (var u in nowDown.Except(wasDown))
                    _onEvent(new RemoteEvent("key", KeyNames.ByConsumer.GetValueOrDefault(u, $"consumer{u:X3}"), true,
                        KeyNames.ConsumerToVk.GetValueOrDefault(u, 0), $"consumer 0x{u:X3} down"));
                foreach (var u in wasDown.Except(nowDown))
                    _onEvent(new RemoteEvent("key", KeyNames.ByConsumer.GetValueOrDefault(u, $"consumer{u:X3}"), false,
                        KeyNames.ConsumerToVk.GetValueOrDefault(u, 0), $"consumer 0x{u:X3} up"));
                _consumerDown[hDevice] = nowDown;
                if (usages.Any(u => u.page != 0x0C))
                    _onEvent(new RemoteEvent("hid", "hid", true, 0, text));
            }
        }
    }

    private static (List<(int page, int usage)> usages, string text) DecodeHidReport(IntPtr pp, byte[] report)
    {
        var usages = new List<(int, int)>();
        var parts = new List<string>();
        foreach (ushort page in new ushort[] { 0x0C, 0x01, 0x09, 0x07 })
        {
            uint maxLen = Native.HidP_MaxUsageListLength(Native.HIDP_INPUT, page, pp);
            if (maxLen == 0) continue;
            var arr = new ushort[maxLen];
            uint n = maxLen;
            int st = Native.HidP_GetUsages(Native.HIDP_INPUT, page, 0, arr, ref n, pp, report, (uint)report.Length);
            if (st == Native.HIDP_STATUS_SUCCESS && n > 0)
            {
                var names = new List<string>();
                for (int i = 0; i < n; i++)
                {
                    usages.Add((page, arr[i]));
                    var lbl = page == 0x0C ? KeyNames.ConsumerName(arr[i]) : null;
                    names.Add($"0x{arr[i]:X3}" + (lbl != null ? $"({lbl})" : ""));
                }
                parts.Add($"{PageName.GetValueOrDefault(page, $"0x{page:X}")}: {string.Join(' ', names)}");
            }
        }
        return (usages, parts.Count > 0 ? string.Join("; ", parts) : "(no usages)");
    }
}

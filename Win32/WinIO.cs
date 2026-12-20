using System.Diagnostics;
using System.Runtime.InteropServices;
using PlayRemote.Core;

namespace PlayRemote.Win32;

/// <summary>Windows 輸出端：送組合鍵、打字到目前視窗、啟動程式。</summary>
public static class WinIO
{
    public static readonly Dictionary<string, int> VK = BuildVk();

    private static readonly HashSet<int> Extended =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0xA3, 0xA5,
        0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB3, 0xA6, 0xA7, 0xAC,
    ];

    private static Dictionary<string, int> BuildVk()
    {
        var vk = new Dictionary<string, int>
        {
            ["ctrl"] = 0x11, ["control"] = 0x11, ["lctrl"] = 0xA2, ["rctrl"] = 0xA3,
            ["shift"] = 0x10, ["lshift"] = 0xA0, ["rshift"] = 0xA1,
            ["alt"] = 0x12, ["lalt"] = 0xA4, ["ralt"] = 0xA5,
            ["win"] = 0x5B, ["lwin"] = 0x5B, ["rwin"] = 0x5C, ["apps"] = 0x5D,
            ["enter"] = 0x0D, ["return"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20,
            ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
            ["capslock"] = 0x14, ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["printscreen"] = 0x2C, ["pause"] = 0x13,
            ["volume_up"] = 0xAF, ["volume_down"] = 0xAE, ["mute"] = 0xAD, ["play_pause"] = 0xB3,
            ["next_track"] = 0xB0, ["prev_track"] = 0xB1,
            ["browser_back"] = 0xA6, ["browser_forward"] = 0xA7, ["browser_home"] = 0xAC,
        };
        for (int i = 1; i <= 24; i++) vk[$"f{i}"] = 0x6F + i;
        foreach (var c in "0123456789") vk[c.ToString()] = c;
        foreach (var c in "abcdefghijklmnopqrstuvwxyz") vk[c.ToString()] = char.ToUpperInvariant(c);
        return vk;
    }

    /// <summary>"ctrl+shift+v" → [0x11, 0x10, 0x56]。也接受 "vk0x7C" 這種寫法。</summary>
    public static List<int> ParseCombo(string combo)
    {
        var keys = new List<int>();
        foreach (var raw in combo.Replace(" ", "").ToLowerInvariant().Split('+'))
        {
            if (raw.Length == 0) continue;
            if (raw.StartsWith("vk0x"))
                keys.Add(Convert.ToInt32(raw[4..], 16));
            else if (VK.TryGetValue(raw, out var vk))
                keys.Add(vk);
            else
                throw new ArgumentException($"不認得的鍵名: {raw}");
        }
        return keys;
    }

    private static Native.INPUT KeyInput(int vk, bool up) => new()
    {
        type = Native.INPUT_KEYBOARD,
        u = new Native.InputUnion
        {
            ki = new Native.KEYBDINPUT
            {
                wVk = (ushort)vk,
                wScan = (ushort)Native.MapVirtualKeyW((uint)vk, Native.MAPVK_VK_TO_VSC),
                dwFlags = (up ? Native.KEYEVENTF_KEYUP : 0) | (Extended.Contains(vk) ? Native.KEYEVENTF_EXTENDEDKEY : 0),
            },
        },
    };

    private static void Send(Native.INPUT[] inputs)
    {
        if (inputs.Length > 0)
            Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
    }

    public static void KeyDown(IReadOnlyList<int> vks) => Send(vks.Select(vk => KeyInput(vk, false)).ToArray());

    public static void KeyUp(IReadOnlyList<int> vks) => Send(vks.Reverse().Select(vk => KeyInput(vk, true)).ToArray());

    /// <summary>按一下組合鍵，例如 "ctrl+shift+v"、"enter"、"win+h"。</summary>
    public static void SendKeys(string combo)
    {
        var vks = ParseCombo(combo);
        KeyDown(vks);
        KeyUp(vks);
    }

    /// <summary>用 Unicode 輸入把文字打進目前焦點的視窗（中文也行）。</summary>
    public static void TypeText(string text)
    {
        var inputs = new List<Native.INPUT>();
        foreach (var ch in text)          // C# 字串本來就是 UTF-16 code unit
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(KeyInput(VK["enter"], false));
                inputs.Add(KeyInput(VK["enter"], true));
                continue;
            }
            foreach (var up in new[] { false, true })
            {
                inputs.Add(new Native.INPUT
                {
                    type = Native.INPUT_KEYBOARD,
                    u = new Native.InputUnion
                    {
                        ki = new Native.KEYBDINPUT
                        {
                            wScan = ch,
                            dwFlags = Native.KEYEVENTF_UNICODE | (up ? Native.KEYEVENTF_KEYUP : 0),
                        },
                    },
                });
            }
        }
        Send(inputs.ToArray());
    }

    /// <summary>補送一個被 hook 擋下的鍵（帶 INJECT_MARK，hook 會放行）。</summary>
    internal static void Inject(int vk, bool down, int scan, uint llFlags, UIntPtr mark)
    {
        Send([new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            u = new Native.InputUnion
            {
                ki = new Native.KEYBDINPUT
                {
                    wVk = (ushort)vk,
                    wScan = (ushort)scan,
                    dwFlags = (down ? 0 : Native.KEYEVENTF_KEYUP) |
                              ((llFlags & Native.LLKHF_EXTENDED) != 0 ? Native.KEYEVENTF_EXTENDEDKEY : 0),
                    dwExtraInfo = mark,
                },
            },
        }]);
    }

    /// <summary>在背景啟動程式（經 cmd.exe，所以 "start ..."、"code ." 之類都能用）。</summary>
    public static void Run(string command)
    {
        var psi = new ProcessStartInfo("cmd.exe", "/s /c \"" + command + "\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppPaths.Here,
        };
        Process.Start(psi)?.Dispose();
    }
}

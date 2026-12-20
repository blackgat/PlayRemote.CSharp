using System.Runtime.InteropServices;
using PlayRemote.Core;

namespace PlayRemote.Win32;

/// <summary>
/// 低階鍵盤 hook（WH_KEYBOARD_LL）。必須在 LoopThread 上建立與使用。
///
/// 實測的限制：hook 比 WM_INPUT 先跑，而且被 hook 擋掉的鍵盤事件不會再產生 WM_INPUT，
/// 所以鍵盤 collection 的鍵（數字、方向、退格）在 hook 當下無法分辨來源。做法：
/// - 鍵盤 collection 的鍵：Raw Input 看到遙控器按下後登記 held，之後自動重複的 down 全擋；第一下會漏（已知限制）。
/// - Consumer 鍵（OK / 返回 / Home / 選單）：「先擋、後補」。hook 先擋下被翻譯出來的 VK，
///   Raw Input 說是遙控器就吞掉，是實體鍵盤就用 SendInput 原樣補送；逾時也補送，鍵不會不見。
/// </summary>
internal sealed class KeyBlocker
{
    public static readonly UIntPtr InjectMark = (UIntPtr)0x504C5952;   // 'PLYR'

    private readonly double _maxAge;
    private readonly double _window;
    private readonly Action<int, bool>? _onBlock;
    private readonly Native.HookProc _proc;                             // 保持委派存活
    private List<(int vk, bool down, int scan, uint flags, double t)> _queue = [];
    private readonly Dictionary<(int, bool), double> _preConsume = [];  // Raw Input 比 hook 先到：之後 hook 看到就直接丟
    private readonly Dictionary<(int, bool), double> _prePass = [];     // Raw Input 比 hook 先到（實體鍵盤）：之後 hook 放行
    private readonly Dictionary<(int, bool), double> _pending = [];
    private readonly HashSet<int> _held = [];
    private IntPtr _hhook;

    public HashSet<int> Queued { get; }
    public int Blocked { get; private set; }
    public int Replayed { get; private set; }

    public KeyBlocker(IEnumerable<int>? queued = null, double maxAge = 0.05, double window = 0.25,
        Action<int, bool>? onBlock = null)
    {
        Queued = [.. queued ?? []];
        _maxAge = maxAge;
        _window = window;
        _onBlock = onBlock;
        _proc = Hook;
    }

    public void Start()
    {
        _hhook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandleW(null), 0);
        if (_hhook == IntPtr.Zero)
            throw new InvalidOperationException($"SetWindowsHookEx 失敗: {Marshal.GetLastWin32Error()}");
    }

    public void Stop()
    {
        if (_hhook != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_hhook);
            _hhook = IntPtr.Zero;
        }
        Flush(force: true);
    }

    // ---- 鍵盤 collection 的鍵（Raw Input 事後登記） ----
    public void Expect(int vk, bool down)
    {
        if (vk == 0) return;
        _pending[(vk, down)] = Mono.Now;
        if (down) _held.Add(vk);
        else _held.Remove(vk);
    }

    // ---- Consumer 鍵（先擋後補） ----
    public void Consume(int vk, bool down)
    {
        if (Pop(vk, down) == null) _preConsume[(vk, down)] = Mono.Now;
    }

    public void Replay(int vk, bool down)
    {
        var item = Pop(vk, down);
        if (item != null) Inject(item.Value);
        else _prePass[(vk, down)] = Mono.Now;
    }

    public void Flush(bool force = false)
    {
        if (_queue.Count == 0) return;
        var now = Mono.Now;
        var keep = new List<(int, bool, int, uint, double)>();
        foreach (var item in _queue)
        {
            if (force || now - item.t > _maxAge) Inject(item);
            else keep.Add(item);
        }
        _queue = keep;
    }

    private (int vk, bool down, int scan, uint flags, double t)? Pop(int vk, bool down)
    {
        for (int i = 0; i < _queue.Count; i++)
        {
            if (_queue[i].vk == vk && _queue[i].down == down)
            {
                var item = _queue[i];
                _queue.RemoveAt(i);
                return item;
            }
        }
        return null;
    }

    private void Inject((int vk, bool down, int scan, uint flags, double t) item)
    {
        WinIO.Inject(item.vk, item.down, item.scan, item.flags, InjectMark);
        Replayed++;
    }

    private IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == 0)
        {
            var kb = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if (kb.dwExtraInfo == InjectMark)                           // 自己補送的，放行
                return Native.CallNextHookEx(_hhook, code, wParam, lParam);
            int msg = (int)wParam;
            bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            int vk = (int)kb.vkCode;
            double now = Mono.Now;
            bool block = false;
            if (Queued.Contains(vk))
            {
                // Consumer 鍵翻譯出來的 VK 帶 injected 旗標，所以這裡不看 injected，只認自己的標記
                var key = (vk, down);
                if (_preConsume.Remove(key, out var t) && now - t < _window)
                    block = true;                                       // 遙控器的，Raw Input 已先到：丟掉
                else if (_prePass.Remove(key, out _))
                    block = false;                                      // 實體鍵盤的，Raw Input 已先到：放行
                else
                {
                    _queue.Add((vk, down, (int)kb.scanCode, kb.flags, now));
                    block = true;                                       // 先擋，等 Raw Input 決定
                }
            }
            else if ((kb.flags & Native.LLKHF_INJECTED) == 0)
            {
                bool had = _pending.Remove((vk, down), out var t);
                if ((had && now - t < _window) || (down && _held.Contains(vk)))
                    block = true;
            }
            if (block)
            {
                Blocked++;
                _onBlock?.Invoke(vk, down);
                return (IntPtr)1;
            }
        }
        return Native.CallNextHookEx(_hhook, code, wParam, lParam);
    }
}

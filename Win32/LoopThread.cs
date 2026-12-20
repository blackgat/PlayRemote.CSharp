using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PlayRemote.Core;

namespace PlayRemote.Win32;

/// <summary>
/// 驅動的輸入執行緒：一個訊息專用視窗 + Win32 訊息迴圈。
/// Raw Input 與低階鍵盤 hook 都在這條執行緒上跑（hook 需要該執行緒持續處理訊息），
/// 其他執行緒的工作用 Post() 排進來，計時用 Delay()，對應 Python 版的 asyncio 迴圈 + pump()。
/// </summary>
internal sealed class LoopThread
{
    private const string ClassName = "PlayRemoteDriverLoop";
    private const uint WM_RUN = Native.WM_APP + 1;
    private static readonly Native.WndProc s_proc = StaticWndProc;     // 保持委派存活
    private static readonly ConcurrentDictionary<IntPtr, LoopThread> s_map = new();
    private static readonly object s_regLock = new();
    private static bool s_registered;

    private readonly ConcurrentQueue<Action> _queue = new();
    private Thread? _thread;
    private volatile bool _stopped;

    public IntPtr Hwnd { get; private set; }

    /// <summary>WM_INPUT 等訊息的處理器；回傳 true 表示已處理（之後仍會呼叫 DefWindowProc）。</summary>
    public Action<uint, IntPtr, IntPtr>? MessageHandler { get; set; }

    /// <summary>每 tickMs 毫秒在迴圈執行緒上觸發一次。</summary>
    public event Action? Tick;

    public sealed class Pending
    {
        internal bool Done;
        internal System.Threading.Timer? Timer;

        /// <summary>只能在迴圈執行緒上呼叫。</summary>
        public void Cancel()
        {
            Done = true;
            Timer?.Dispose();
        }
    }

    public void Start(Action init, uint tickMs)
    {
        Exception? error = null;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            try
            {
                Hwnd = CreateWindow();
                s_map[Hwnd] = this;
                Native.SetTimer(Hwnd, (UIntPtr)1, tickMs, IntPtr.Zero);
                init();
            }
            catch (Exception e)
            {
                error = e;
            }
            ready.Set();
            if (error == null)
            {
                while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessageW(ref msg);
                }
            }
            if (Hwnd != IntPtr.Zero)
            {
                Native.KillTimer(Hwnd, (UIntPtr)1);
                s_map.TryRemove(Hwnd, out _);
                Native.DestroyWindow(Hwnd);
                Hwnd = IntPtr.Zero;
            }
        })
        {
            IsBackground = true,
            Name = "PlayRemote driver loop",
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        ready.Wait();
        if (error != null)
        {
            _thread.Join(2000);
            throw error;
        }
    }

    /// <summary>從任何執行緒把工作排到迴圈執行緒。</summary>
    public void Post(Action action)
    {
        if (_stopped) return;
        _queue.Enqueue(action);
        Native.PostMessageW(Hwnd, WM_RUN, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>ms 毫秒後在迴圈執行緒執行（對應 loop.call_later），可用回傳值取消。</summary>
    public Pending Delay(double ms, Action action)
    {
        var p = new Pending();
        p.Timer = new System.Threading.Timer(_ => Post(() =>
        {
            if (p.Done) return;
            p.Done = true;
            p.Timer?.Dispose();
            action();
        }), null, (long)Math.Max(0, ms), Timeout.Infinite);
        return p;
    }

    /// <summary>在迴圈執行緒上執行 cleanup 後結束迴圈，最多等 timeoutMs。</summary>
    public void Stop(Action cleanup, int timeoutMs = 5000)
    {
        if (_thread == null || _stopped) return;
        Post(() =>
        {
            try { cleanup(); }
            catch (Exception e) { Log.Write($"收尾失敗: {e.Message}"); }
            _stopped = true;
            Native.PostQuitMessage(0);
        });
        _thread.Join(timeoutMs);
    }

    public bool IsLoopThread => Thread.CurrentThread == _thread;

    private static IntPtr CreateWindow()
    {
        var hInst = Native.GetModuleHandleW(null);
        lock (s_regLock)
        {
            if (!s_registered)
            {
                var wc = new Native.WNDCLASS
                {
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_proc),
                    hInstance = hInst,
                    lpszClassName = ClassName,
                };
                if (Native.RegisterClassW(ref wc) == 0 && Marshal.GetLastWin32Error() != 1410)   // 1410 = 已存在
                    throw new InvalidOperationException($"RegisterClass 失敗: {Marshal.GetLastWin32Error()}");
                s_registered = true;
            }
        }
        var hwnd = Native.CreateWindowExW(0, ClassName, "playremote", 0, 0, 0, 0, 0,
            Native.HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindow 失敗: {Marshal.GetLastWin32Error()}");
        return hwnd;
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (s_map.TryGetValue(hwnd, out var self))
        {
            try
            {
                switch (msg)
                {
                    case WM_RUN:
                        while (self._queue.TryDequeue(out var a))
                        {
                            try { a(); }
                            catch (Exception e) { Log.Write($"內部錯誤: {e.GetType().Name}: {e.Message}"); }
                        }
                        return IntPtr.Zero;
                    case Native.WM_TIMER:
                        self.Tick?.Invoke();
                        return IntPtr.Zero;
                    case Native.WM_INPUT:
                        self.MessageHandler?.Invoke(msg, wParam, lParam);
                        break;          // WM_INPUT 之後仍交給 DefWindowProc 收尾
                }
            }
            catch (Exception e)
            {
                Log.Write($"訊息處理錯誤: {e.GetType().Name}: {e.Message}");
            }
        }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}

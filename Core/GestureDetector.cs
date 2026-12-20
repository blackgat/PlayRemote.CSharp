using PlayRemote.Win32;

namespace PlayRemote.Core;

/// <summary>
/// 單擊 / 雙擊 / 長按 的手勢判定。只在 LoopThread 上呼叫。
/// - 只設單擊的鍵在「按下」當下就觸發（最快）。
/// - 有設雙擊的鍵，單擊要等雙擊窗過了才觸發。
/// - 有設長按的鍵，按住超過 longMs 觸發長按並抑制單擊。
/// </summary>
internal sealed class GestureDetector
{
    private sealed class State
    {
        public LoopThread.Pending? PendingSingle;
        public LoopThread.Pending? LongTimer;
        public bool LongFired;
        public bool IgnoreUp;
        public bool IsDown;
    }

    private readonly LoopThread _loop;
    private readonly Action<string, KeyEntry, string> _fire;
    private readonly double _doubleMs;
    private readonly double _longMs;
    private readonly Dictionary<string, State> _state = [];

    public GestureDetector(LoopThread loop, Action<string, KeyEntry, string> fire, double doubleMs, double longMs)
    {
        _loop = loop;
        _fire = fire;
        _doubleMs = doubleMs;
        _longMs = longMs;
    }

    private State G(string name)
    {
        if (!_state.TryGetValue(name, out var g)) _state[name] = g = new State();
        return g;
    }

    /// <summary>沒有按下 / 放開之分的事件（滾輪）。</summary>
    public void Instant(string name, KeyEntry entry) => _fire(name, entry, "single");

    public void Down(string name, KeyEntry entry)
    {
        var g = G(name);
        if (g.IsDown) return;                       // 鍵盤自動重複的 down，忽略
        g.IsDown = true;
        if (g.PendingSingle != null)                // 雙擊窗內的第二次按下
        {
            g.PendingSingle.Cancel();
            g.PendingSingle = null;
            g.IgnoreUp = true;
            _fire(name, entry, "double");
            return;
        }
        g.LongFired = false;
        if (entry.Long != null)
        {
            g.LongTimer = _loop.Delay(_longMs, () =>
            {
                g.LongTimer = null;
                g.LongFired = true;
                _fire(name, entry, "long");
            });
        }
        else if (entry.Double == null)
        {
            g.IgnoreUp = true;                      // 只有單擊：按下就觸發，反應最快
            _fire(name, entry, "single");
        }
    }

    public void Up(string name, KeyEntry entry)
    {
        var g = G(name);
        g.IsDown = false;
        if (g.LongTimer != null)
        {
            g.LongTimer.Cancel();
            g.LongTimer = null;
        }
        if (g.LongFired)
        {
            g.LongFired = false;
            return;
        }
        if (g.IgnoreUp)
        {
            g.IgnoreUp = false;
            return;
        }
        if (entry.Double != null)
        {
            g.PendingSingle = _loop.Delay(_doubleMs, () =>
            {
                g.PendingSingle = null;
                _fire(name, entry, "single");
            });
        }
        else
        {
            _fire(name, entry, "single");
        }
    }
}

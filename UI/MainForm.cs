using System.Diagnostics;
using Microsoft.Win32;
using PlayRemote.Core;

namespace PlayRemote.UI;

/// <summary>
/// 設定視窗 + 系統匣：遙控器圖、每個鍵的單擊 / 雙擊 / 長按動作、語音鍵設定、連線狀態與電量。
/// 驅動在背景執行緒跑；按「儲存並套用」會寫回 config.toml 並重新啟動驅動。
/// </summary>
internal sealed class MainForm : Form
{
    private const string AppName = "PlayRemote";

    private static readonly (string name, string title, string icon)[] LeftKeys =
    [
        ("power", "電源鍵", "⏻"), ("up", "上鍵", "︿"), ("down", "下鍵", "﹀"), ("left", "左鍵", "〈"),
        ("right", "右鍵", "〉"), ("ok", "確定鍵", "◎"), ("back", "返回鍵", "↶"), ("home", "主頁鍵", "⌂"),
        ("menu", "選單鍵", "≡"), ("backspace", "退格鍵", "⌫"),
    ];
    private static readonly (string name, string title, string icon)[] RightKeys =
        [.. new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 0 }.Select(d => (d.ToString(), $"數字 {d}", d.ToString()))];
    private static readonly Dictionary<string, string> Unmappable = new()
    {
        ["blue"] = "藍色鍵", ["green"] = "綠色鍵", ["red"] = "紅色鍵", ["yellow"] = "黃色鍵", ["mouse"] = "滑鼠鍵",
    };

    private readonly string _configPath;
    private AppConfig _cfg;
    private Driver? _driver;
    private readonly Dictionary<string, KeyCard> _cards = [];
    private readonly ToolTip _tips = new();
    private readonly HashSet<string> _warned = [];
    private readonly object _logFileLock = new();
    private bool _allowShow;
    private bool _quitting;

    private CheckBox _enabled = null!;
    private Label _device = null!;
    private RemoteView _remote = null!;
    private VoiceCard _voiceCard = null!;
    private Label _statusLine = null!;
    private Button _btnSave = null!;
    private TextBox _logView = null!;
    private NotifyIcon _tray = null!;
    private ToolStripMenuItem _miAutostart = null!;

    public MainForm(bool startHidden, string configPath)
    {
        _configPath = configPath;
        _allowShow = !startHidden;
        try
        {
            _cfg = ConfigStore.Load(configPath);
        }
        catch (Exception e)
        {
            _cfg = new AppConfig();
            MessageBox.Show($"讀取設定檔失敗，暫用預設值：\n{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        Log.Line += OnLogLine;
        BuildUi();
        BuildTray();
        SetStatus(false, null);
        StartDriver();
    }

    // ---------------- 啟動時只顯示系統匣 ----------------
    protected override void SetVisibleCore(bool value)
    {
        if (!_allowShow)
        {
            value = false;
            if (!IsHandleCreated) CreateHandle();
        }
        base.SetVisibleCore(value);
    }

    // ---------------- UI ----------------
    private void BuildUi()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"{AppName} 設定";
        Font = new Font("Microsoft JhengHei UI", 9.75f);
        ClientSize = new Size(1080, 760);
        MinimumSize = new Size(820, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        var icoPath = AppPaths.Asset("PlayRemote.ico");
        if (File.Exists(icoPath)) Icon = new Icon(icoPath);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12, 10, 12, 10) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 標題列
        var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = new Label { Text = "按鍵映射", AutoSize = true, Font = new Font(Font.FontFamily, 16f, FontStyle.Bold), Anchor = AnchorStyles.Left };
        _enabled = new CheckBox { Text = "啟用自定義按鍵功能", AutoSize = true, Checked = _cfg.Input.Enabled, Anchor = AnchorStyles.Left, Margin = new Padding(16, 3, 3, 3) };
        _enabled.CheckedChanged += (_, _) => MarkDirty();
        _device = new Label
        {
            AutoSize = true,
            Padding = new Padding(12, 6, 12, 6),
            BackColor = Color.FromArgb(0xee, 0xf3, 0xff),
            BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.Right,
        };
        top.Controls.Add(title, 0, 0);
        top.Controls.Add(_enabled, 1, 0);
        top.Controls.Add(_device, 3, 0);
        root.Controls.Add(top, 0, 0);

        // 三欄
        var cols = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        cols.Controls.Add(MakeColumn(LeftKeys.Select(k => (Control)MakeCard(k.name, k.title, k.icon))), 0, 0);
        _remote = new RemoteView { Dock = DockStyle.Fill };
        _remote.SpotClicked += OnRemoteClick;
        cols.Controls.Add(_remote, 1, 0);
        _voiceCard = new VoiceCard(_cfg.Voice, _tips);
        _voiceCard.Changed += MarkDirty;
        var right = new List<Control> { _voiceCard };
        right.AddRange(RightKeys.Select(k => (Control)MakeCard(k.name, k.title, k.icon)));
        cols.Controls.Add(MakeColumn(right), 2, 0);
        root.Controls.Add(cols, 0, 1);

        // 底部
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 3; i++) bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _statusLine = new Label { AutoSize = true, ForeColor = Color.FromArgb(0x55, 0x55, 0x55), Anchor = AnchorStyles.Left, AutoEllipsis = true };
        var btnLog = new CheckBox
        {
            Text = "記錄", Appearance = Appearance.Button, AutoSize = false, Size = new Size(72, 30),
            TextAlign = ContentAlignment.MiddleCenter, Anchor = AnchorStyles.Right,
        };
        btnLog.CheckedChanged += (_, _) => _logView.Visible = btnLog.Checked;
        var btnOpen = new Button { Text = "開啟設定檔", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        btnOpen.Click += (_, _) => OpenPath(_configPath);
        _btnSave = new Button
        {
            Text = "儲存並套用",
            AutoSize = true,
            Padding = new Padding(14, 3, 14, 3),
            BackColor = Color.FromArgb(0x2f, 0x6f, 0xed),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font(Font, FontStyle.Bold),
        };
        _btnSave.FlatAppearance.BorderSize = 0;
        _btnSave.Click += (_, _) => SaveAndApply();
        bottom.Controls.Add(_statusLine, 0, 0);
        bottom.Controls.Add(btnLog, 1, 0);
        bottom.Controls.Add(btnOpen, 2, 0);
        bottom.Controls.Add(_btnSave, 3, 0);
        root.Controls.Add(bottom, 0, 2);

        _logView = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 160,
            Dock = DockStyle.Fill,
            Visible = false,
            Font = new Font("Consolas", 9f),
            BackColor = Color.FromArgb(0xfa, 0xfa, 0xfa),
            Margin = new Padding(0, 8, 0, 0),
        };
        root.Controls.Add(_logView, 0, 3);

        Controls.Add(root);
        ResumeLayout(false);
        PerformLayout();
    }

    private static Panel MakeColumn(IEnumerable<Control> items)
    {
        var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(4, 0, 8, 0) };
        foreach (var c in items.Reverse())          // Dock=Top 時後加入的在上面，所以反向加入
        {
            c.Dock = DockStyle.Top;
            p.Controls.Add(c);
        }
        return p;
    }

    private KeyCard MakeCard(string name, string title, string icon)
    {
        if (!_cfg.Keys.TryGetValue(name, out var entry))
            _cfg.Keys[name] = entry = new KeyEntry();
        var card = new KeyCard(name, title, icon, entry, _tips);
        card.Changed += MarkDirty;
        _cards[name] = card;
        return card;
    }

    private void MarkDirty() => _btnSave.Text = "儲存並套用 ●";

    private void SetStatus(bool connected, int? battery)
    {
        var text = $"{_cfg.Remote.Name}\n{(connected ? "● 已連線" : "○ 未連線")}";
        if (battery != null) text += $"　電量 {battery}%";
        _device.Text = text;
        _device.ForeColor = connected ? Color.FromArgb(0x1b, 0x7f, 0x3b) : Color.FromArgb(0x55, 0x55, 0x55);
        var tip = $"{AppName}：{(connected ? "已連線" : "未連線")}" + (battery != null ? $"，電量 {battery}%" : "");
        if (_tray != null) _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void Ui(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { /* 視窗已關 */ }
    }

    // ---------------- 驅動 ----------------
    private void StartDriver()
    {
        StopDriver();
        var drv = new Driver(_cfg);
        drv.StatusChanged += (c, b) => Ui(() => SetStatus(c, b));
        drv.KeyFired += (n, _) => Ui(() => OnKeyFired(n));
        _statusLine.Text = "驅動啟動中…";
        try
        {
            drv.Start();
            _driver = drv;
        }
        catch (Exception e)
        {
            Log.Write($"驅動停止: {e.GetType().Name}: {e.Message}");
            OnCrash($"{e.GetType().Name}: {e.Message}");
        }
    }

    private void StopDriver()
    {
        var d = _driver;
        _driver = null;
        if (d == null) return;
        UseWaitCursor = true;
        try { d.Stop(); }
        finally { UseWaitCursor = false; }
        SetStatus(false, null);
    }

    private void OnCrash(string msg)
    {
        _device.Text = "驅動已停止\n⚠ 發生錯誤，請看「記錄」";
        _logView.Visible = true;
        MessageBox.Show(this, $"驅動發生錯誤而停止：\n{msg}\n\n修正設定後按「儲存並套用」或從系統匣「重新啟動驅動」。",
            AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void OnLogLine(string line)
    {
        // 寫檔放在背景，避免在鍵盤 hook 回呼裡做 I/O
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_logFileLock)
            {
                try { File.AppendAllText(AppPaths.LogFile, line + "\n"); } catch { /* 忽略 */ }
            }
        });
        Ui(() =>
        {
            if (_logView.Lines.Length > 500)
                _logView.Lines = _logView.Lines[^400..];
            _logView.AppendText(line + Environment.NewLine);
            var idx = line.IndexOf('⚠');
            if (idx >= 0)
            {
                var msg = line[(idx + 1)..].Trim();
                if (_warned.Add(msg)) BeginInvoke(() => MessageBox.Show(this, msg, AppName));
            }
            _statusLine.Text = line.Length > 10 ? line[10..] : line;
        });
    }

    private void OnRemoteClick(string name)
    {
        if (_cards.TryGetValue(name, out var card))
        {
            card.Highlight(true);
            FlashOff(card, 600);
            if (card.Parent is ScrollableControl sc) sc.ScrollControlIntoView(card);
        }
        else if (name == "voice")
        {
            _voiceCard.Highlight(true);
            FlashOff(_voiceCard, 600);
            if (_voiceCard.Parent is ScrollableControl sc) sc.ScrollControlIntoView(_voiceCard);
        }
        else if (Unmappable.TryGetValue(name, out var label))
        {
            _statusLine.Text = $"{label}：按下時不會送任何訊號給電腦（可能是紅外線或遙控器本機功能），無法設定";
        }
    }

    private void OnKeyFired(string name)
    {
        _remote.Flash(name);
        if (_cards.TryGetValue(name, out var card))
        {
            card.Highlight(true);
            FlashOff(card, 400);
        }
    }

    private static void FlashOff(CardPanel card, int ms)
    {
        var t = new System.Windows.Forms.Timer { Interval = ms };
        t.Tick += (_, _) =>
        {
            t.Stop();
            t.Dispose();
            card.Highlight(false);
        };
        t.Start();
    }

    private void SaveAndApply()
    {
        _cfg.Input.Enabled = _enabled.Checked;
        _voiceCard.ApplyTo(_cfg.Voice);
        try
        {
            ConfigStore.Save(_configPath, _cfg);
        }
        catch (Exception e)
        {
            MessageBox.Show(this, $"寫入設定失敗：{e.Message}", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _btnSave.Text = "儲存並套用";
        _statusLine.Text = "已儲存，重新啟動驅動…";
        try
        {
            var fresh = ConfigStore.Load(_configPath);
            // 卡片持有的 KeyEntry 物件要沿用，只更新其他欄位
            _cfg.Remote = fresh.Remote;
            _cfg.Input = fresh.Input;
            _cfg.Voice = fresh.Voice;
        }
        catch (Exception e)
        {
            Log.Write($"重新讀取設定失敗: {e.Message}");
        }
        StartDriver();
    }

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) { MessageBox.Show($"無法開啟：{e.Message}", AppName); }
    }

    // ---------------- 系統匣 ----------------
    private void BuildTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("開啟設定", null, (_, _) => ShowWindow());
        menu.Items.Add("重新啟動驅動", null, (_, _) => StartDriver());
        _miAutostart = new ToolStripMenuItem("開機時自動啟動") { CheckOnClick = true, Checked = Autostart.Enabled };
        _miAutostart.CheckedChanged += (_, _) =>
        {
            try { Autostart.Set(_miAutostart.Checked); }
            catch (Exception e) { MessageBox.Show(this, $"設定開機自啟失敗：{e.Message}", AppName); }
        };
        menu.Items.Add(_miAutostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("結束", null, (_, _) => Quit());
        _tray = new NotifyIcon
        {
            Icon = Icon ?? SystemIcons.Application,
            Text = AppName,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
    }

    private void ShowWindow()
    {
        _allowShow = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quitting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(3000, AppName, "仍在背景執行，從系統匣圖示可以再打開或結束。", ToolTipIcon.Info);
            return;
        }
        Log.Line -= OnLogLine;
        _tray.Visible = false;
        StopDriver();
        base.OnFormClosing(e);
    }

    private void Quit()
    {
        _quitting = true;
        Close();
        Application.Exit();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray?.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>開機自啟（HKCU\...\Run）。</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PlayRemote";

    public static bool Enabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) != null;
        }
    }

    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                      ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --tray");
        else k.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

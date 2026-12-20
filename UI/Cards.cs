using PlayRemote.Audio;
using PlayRemote.Core;
using PlayRemote.Win32;

namespace PlayRemote.UI;

/// <summary>圓角卡片底板（外層留間距，內層畫圓角框）。</summary>
internal class CardPanel : Panel
{
    private static readonly Color NormalBack = Color.FromArgb(0xf5, 0xf5, 0xf7);
    private static readonly Color NormalBorder = Color.FromArgb(0xe1, 0xe1, 0xe6);
    private static readonly Color HiBack = Color.FromArgb(0xe3, 0xed, 0xff);
    private static readonly Color HiBorder = Color.FromArgb(0x4f, 0x8c, 0xff);
    private bool _highlight;

    protected readonly Panel Body;

    public CardPanel()
    {
        DoubleBuffered = true;
        Padding = new Padding(2, 2, 2, 10);
        Body = new Panel { Dock = DockStyle.Fill, BackColor = NormalBack, Padding = new Padding(10, 6, 10, 8) };
        Controls.Add(Body);
        Body.Paint += (_, e) =>
        {
            using var pen = new Pen(_highlight ? HiBorder : NormalBorder);
            e.Graphics.DrawRectangle(pen, 0, 0, Body.Width - 1, Body.Height - 1);
        };
        Body.Resize += (_, _) => Body.Invalidate();
    }

    public void Highlight(bool on)
    {
        _highlight = on;
        Body.BackColor = on ? HiBack : NormalBack;
        Body.Invalidate();
    }
}

/// <summary>一個鍵的卡片：標題、擋鍵勾選、單擊 / 雙擊 / 長按三個按鈕。</summary>
internal sealed class KeyCard : CardPanel
{
    private static readonly HashSet<string> KeyboardKeys =
        ["up", "down", "left", "right", "backspace", "1", "2", "3", "4", "5", "6", "7", "8", "9", "0"];

    private readonly KeyEntry _entry;
    private readonly string _title;
    private readonly Dictionary<string, Button> _buttons = [];

    public string KeyName { get; }
    public event Action? Changed;

    public KeyCard(string name, string title, string icon, KeyEntry entry, ToolTip tips)
    {
        KeyName = name;
        _entry = entry;
        _title = title;
        Height = 104;

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, BackColor = Color.Transparent };
        for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var lbl = new Label
        {
            Text = $"{icon}  {title}",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font(Font.FontFamily, 10f, FontStyle.Bold),
        };
        grid.Controls.Add(lbl, 0, 0);

        if (KeyNames.NameToVk.ContainsKey(name))
        {
            var block = new CheckBox { Text = "擋掉原本按鍵", AutoSize = true, Anchor = AnchorStyles.Right, Checked = entry.Block };
            if (KeyboardKeys.Contains(name))
                tips.SetToolTip(block, "此鍵的第一下仍會傳給目前視窗（Windows 限制），長按的重複會擋掉");
            block.CheckedChanged += (_, _) =>
            {
                _entry.Block = block.Checked;
                Changed?.Invoke();
            };
            grid.Controls.Add(block, 1, 0);
            grid.SetColumnSpan(block, 2);
        }

        int col = 0;
        foreach (var g in ConfigStore.Gestures)
        {
            var b = new Button
            {
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(0xe8, 0xe8, 0xec),
                Margin = new Padding(3),
                UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(0xd8, 0xd8, 0xe0);
            b.Click += (_, _) => Edit(g);
            _buttons[g] = b;
            grid.Controls.Add(b, col++, 1);
        }
        Body.Controls.Add(grid);
        Refresh2();
    }

    private void Refresh2()
    {
        foreach (var (g, b) in _buttons)
            b.Text = $"{ConfigStore.GestureName[g]}\n{ActionSummary(_entry.Get(g))}";
    }

    private void Edit(string g)
    {
        using var dlg = new ActionDialog($"{_title} — {ConfigStore.GestureName[g]}", _entry.Get(g));
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK)
        {
            _entry.Set(g, dlg.ResultAction);
            Refresh2();
            Changed?.Invoke();
        }
    }

    public static string ActionSummary(ActionSpec? act)
    {
        if (act == null) return "未設定";
        switch (act.Kind)
        {
            case "run":
                var cmd = act.Value.Trim().Trim('"');
                if (cmd.Length == 0) return "開啟 ?";
                var first = act.Value.Trim().StartsWith('"')
                    ? act.Value.Trim().Split('"', StringSplitOptions.RemoveEmptyEntries)[0]
                    : cmd.Split(' ')[0];
                return "開啟 " + Path.GetFileNameWithoutExtension(first);
            case "keys":
                return act.Value;
            case "text":
                return "打字：" + (act.Value.Length > 8 ? act.Value[..8] + "…" : act.Value);
            default:
                return "未設定";
        }
    }
}

/// <summary>語音鍵設定卡片。</summary>
internal sealed class VoiceCard : CardPanel
{
    private static readonly string[] HotkeyPresets = ["f8", "win+h", "ctrl+win", "f13", "f18"];
    private static readonly (string key, string label)[] StyleOptions = [("hold", "按住（hold）"), ("tap", "各按一下（tap，切換式）")];
    private const string VoiceHint = "SogaType：熱鍵 f8；SogaType 設「按住說話」用 hold，設「切換」用 tap。Windows 內建語音輸入：win+h、tap。";
    private const string SttPlaceholder = "內建模式用，{wav} 代表錄音檔，例如 whisper-cli.exe -m model.bin -l zh -nt -np -f {wav}";

    private readonly VoiceConfig _voice;
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly ComboBox _hotkey = new() { DropDownStyle = ComboBoxStyle.DropDown, Dock = DockStyle.Fill };
    private readonly ComboBox _style = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly CheckBox _vmic = new()
    {
        Text = "把遙控器的麥克風當成電腦的預設麥克風（需要 VB-CABLE）",
        AutoSize = false,
        Height = 44,
        Dock = DockStyle.Fill,
        CheckAlign = ContentAlignment.TopLeft,
        TextAlign = ContentAlignment.TopLeft,
    };
    private readonly Label _vmicNote = new() { AutoSize = true, ForeColor = Color.Gray, Anchor = AnchorStyles.Left | AnchorStyles.Right };
    private readonly TextBox _stt = new() { Dock = DockStyle.Fill, PlaceholderText = SttPlaceholder };
    private readonly CheckBox _saveWav = new() { Text = "保留每段錄音（captures/）", AutoSize = true };

    public event Action? Changed;

    public VoiceCard(VoiceConfig voice, ToolTip tips)
    {
        _voice = voice;
        Height = 300;

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Color.Transparent };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var title = new Label { Text = "🎤  語音鍵", AutoSize = true, Font = new Font(Font.FontFamily, 10f, FontStyle.Bold) };
        grid.Controls.Add(title, 0, 0); grid.SetColumnSpan(title, 2);

        grid.Controls.Add(new Label { Text = "按住說話時：", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        _mode.Items.AddRange(["轉給其他語音輸入 App（按住它的熱鍵）", "內建：放開後跑辨識指令並打字", "只存錄音檔"]);
        _mode.SelectedIndex = voice.Mode switch { "builtin" => 1, "none" => 2, _ => 0 };
        grid.Controls.Add(_mode, 1, 1);

        grid.Controls.Add(new Label { Text = "熱鍵：", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        var hk = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty, AutoSize = true };
        hk.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        hk.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        _hotkey.Items.AddRange(HotkeyPresets);
        if (!HotkeyPresets.Contains(voice.Hotkey)) _hotkey.Items.Insert(0, voice.Hotkey);
        _hotkey.Text = voice.Hotkey;
        tips.SetToolTip(_hotkey, "點一下從常用熱鍵選，或直接輸入（例如 f8、win+h、ctrl+win）。\n要跟你的語音輸入 App 設的那顆一樣。");
        _style.Items.AddRange(StyleOptions.Select(s => (object)s.label).ToArray());
        var si = Array.FindIndex(StyleOptions, s => s.key == voice.HotkeyStyle);
        _style.SelectedIndex = si >= 0 ? si : 0;
        hk.Controls.Add(_hotkey, 0, 0);
        hk.Controls.Add(_style, 1, 0);
        grid.Controls.Add(hk, 1, 2);

        _vmic.Checked = voice.VirtualMic.Enabled;
        grid.Controls.Add(_vmic, 0, 3); grid.SetColumnSpan(_vmic, 2);
        grid.Controls.Add(_vmicNote, 0, 4); grid.SetColumnSpan(_vmicNote, 2);

        grid.Controls.Add(new Label { Text = "辨識指令：", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 5);
        _stt.Text = voice.Stt.Command;
        grid.Controls.Add(_stt, 1, 5);

        _saveWav.Checked = voice.SaveWav;
        grid.Controls.Add(_saveWav, 0, 6); grid.SetColumnSpan(_saveWav, 2);

        var hint = new Label
        {
            Text = VoiceHint, AutoSize = true, ForeColor = Color.DimGray,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 6, 3, 0),
        };
        grid.Controls.Add(hint, 0, 7); grid.SetColumnSpan(hint, 2);
        Body.Controls.Add(grid);

        _mode.SelectedIndexChanged += (_, _) => Changed?.Invoke();
        _style.SelectedIndexChanged += (_, _) => Changed?.Invoke();
        _hotkey.TextChanged += (_, _) => Changed?.Invoke();
        _stt.TextChanged += (_, _) => Changed?.Invoke();
        _vmic.CheckedChanged += (_, _) => Changed?.Invoke();
        _saveWav.CheckedChanged += (_, _) => Changed?.Invoke();

        HandleCreated += (_, _) => CheckVirtualMic();
    }

    private void CheckVirtualMic()
    {
        var vm = _voice.VirtualMic;
        Task.Run(() =>
        {
            string text;
            try
            {
                using var mic = new VirtualMic(vm.Playback, vm.Capture, _ => { });
                text = mic.Available ? "已找到 VB-CABLE，可以使用" : "找不到 VB-CABLE：請到 vb-audio.com/Cable 安裝後重開電腦";
            }
            catch (Exception e)
            {
                text = $"虛擬麥克風不可用：{e.Message}";
            }
            if (IsHandleCreated) BeginInvoke(() => _vmicNote.Text = text);
        });
    }

    public void ApplyTo(VoiceConfig voice)
    {
        voice.Mode = new[] { "hotkey", "builtin", "none" }[Math.Max(0, _mode.SelectedIndex)];
        var hk = _hotkey.Text.Trim();
        voice.Hotkey = hk.Length > 0 ? hk : "f8";
        voice.HotkeyStyle = StyleOptions[Math.Max(0, _style.SelectedIndex)].key;
        voice.VirtualMic.Enabled = _vmic.Checked;
        voice.Stt.Command = _stt.Text.Trim();
        voice.SaveWav = _saveWav.Checked;
    }
}

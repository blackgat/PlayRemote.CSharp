using PlayRemote.Core;

namespace PlayRemote.UI;

/// <summary>編輯一個手勢的動作：未設定 / 開啟程式 / 送組合鍵 / 打字。</summary>
internal sealed class ActionDialog : Form
{
    private readonly RadioButton _rNone = new() { Text = "未設定（不做任何事）", AutoSize = true };
    private readonly RadioButton _rRun = new() { Text = "開啟程式或執行指令", AutoSize = true };
    private readonly RadioButton _rKeys = new() { Text = "送出按鍵組合（例如 ctrl+shift+v、enter、win+d）", AutoSize = true };
    private readonly RadioButton _rText = new() { Text = "打字", AutoSize = true };
    private readonly TextBox _eRun = new() { PlaceholderText = "例如 notepad、\"C:\\Program Files\\...\\app.exe\"、code .", Dock = DockStyle.Fill };
    private readonly TextBox _eKeys = new() { PlaceholderText = "ctrl+shift+v", Dock = DockStyle.Fill };
    private readonly TextBox _eText = new() { PlaceholderText = "要打進目前視窗的文字", Dock = DockStyle.Fill };

    public ActionDialog(string title, ActionSpec? act)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(500, 280);

        var lay = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(12) };
        lay.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        lay.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var browse = new Button { Text = "瀏覽…", AutoSize = true };
        browse.Click += (_, _) => Browse();

        lay.Controls.Add(_rNone, 0, 0); lay.SetColumnSpan(_rNone, 2);
        lay.Controls.Add(_rRun, 0, 1); lay.SetColumnSpan(_rRun, 2);
        lay.Controls.Add(_eRun, 0, 2); lay.Controls.Add(browse, 1, 2);
        lay.Controls.Add(_rKeys, 0, 3); lay.SetColumnSpan(_rKeys, 2);
        lay.Controls.Add(_eKeys, 0, 4); lay.SetColumnSpan(_eKeys, 2);
        lay.Controls.Add(_rText, 0, 5); lay.SetColumnSpan(_rText, 2);
        lay.Controls.Add(_eText, 0, 6); lay.SetColumnSpan(_eText, 2);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
        var ok = new Button { Text = "確定", DialogResult = DialogResult.OK, AutoSize = true };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        lay.Controls.Add(buttons, 0, 7); lay.SetColumnSpan(buttons, 2);
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.Add(lay);

        // 在輸入框打字時自動選到對應的選項
        _eRun.TextChanged += (_, _) => { if (_eRun.Focused) _rRun.Checked = true; };
        _eKeys.TextChanged += (_, _) => { if (_eKeys.Focused) _rKeys.Checked = true; };
        _eText.TextChanged += (_, _) => { if (_eText.Focused) _rText.Checked = true; };

        switch (act?.Kind)
        {
            case "run": _rRun.Checked = true; _eRun.Text = act.Value; break;
            case "keys": _rKeys.Checked = true; _eKeys.Text = act.Value; break;
            case "text": _rText.Checked = true; _eText.Text = act.Value; break;
            default: _rNone.Checked = true; break;
        }
        ResumeLayout(false);
        PerformLayout();
    }

    private void Browse()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "選擇程式",
            Filter = "程式 (*.exe;*.bat;*.cmd;*.lnk)|*.exe;*.bat;*.cmd;*.lnk|所有檔案 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            var fn = dlg.FileName;
            _eRun.Text = fn.Contains(' ') ? $"\"{fn}\"" : fn;
            _rRun.Checked = true;
        }
    }

    public ActionSpec? ResultAction
    {
        get
        {
            if (_rRun.Checked && _eRun.Text.Trim().Length > 0) return new ActionSpec("run", _eRun.Text.Trim());
            if (_rKeys.Checked && _eKeys.Text.Trim().Length > 0) return new ActionSpec("keys", _eKeys.Text.Trim());
            if (_rText.Checked && _eText.Text.Length > 0) return new ActionSpec("text", _eText.Text);
            return null;
        }
    }
}

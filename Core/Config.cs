using System.Globalization;
using System.Text;
using Tomlyn;
using Tomlyn.Model;

namespace PlayRemote.Core;

/// <summary>一個動作：run（執行指令）/ keys（組合鍵）/ text（打字）。</summary>
public sealed record ActionSpec(string Kind, string Value);

/// <summary>一個鍵的設定：是否擋掉原本按鍵，以及單擊 / 雙擊 / 長按三種動作。</summary>
public sealed class KeyEntry
{
    public bool Block;
    public ActionSpec? Single, Double, Long;

    public ActionSpec? Get(string gesture) => gesture switch
    {
        "single" => Single,
        "double" => Double,
        "long" => Long,
        _ => null,
    };

    public void Set(string gesture, ActionSpec? action)
    {
        switch (gesture)
        {
            case "single": Single = action; break;
            case "double": Double = action; break;
            case "long": Long = action; break;
        }
    }
}

public sealed class RemoteConfig
{
    public string Name = "PlayRemote";
    public string Address = "";
    public double ReconnectSeconds = 5;
    public string Transport = "usb";
}

public sealed class InputConfig
{
    public bool Enabled = true;
    public double DoubleClickMs = 600;
    public double LongPressMs = 500;
}

public sealed class VirtualMicConfig
{
    public bool Enabled;
    public string Playback = "CABLE Input";
    public string Capture = "CABLE Output";
}

public sealed class SttConfig
{
    public string Command = "";
    public bool TypeResult = true;
    public string Append = "";
}

public sealed class VoiceConfig
{
    public string Mode = "hotkey";          // hotkey / builtin / none
    public string Hotkey = "f8";
    public string HotkeyStyle = "hold";     // hold / tap
    public bool SaveWav;
    public double MinSeconds = 0.3;
    public VirtualMicConfig VirtualMic = new();
    public SttConfig Stt = new();
}

public sealed class AppConfig
{
    public RemoteConfig Remote = new();
    public InputConfig Input = new();
    public VoiceConfig Voice = new();
    /// <summary>鍵名 → 設定（保持設定檔裡的順序）。</summary>
    public Dictionary<string, KeyEntry> Keys = new();
}

/// <summary>config.toml 的讀寫。讀用 Tomlyn；寫用自己的序列化（只支援本專案的設定結構，與 Python 版輸出相同）。</summary>
public static class ConfigStore
{
    public static readonly string[] Gestures = ["single", "double", "long"];
    public static readonly string[] ActionKinds = ["run", "keys", "text"];
    public static readonly Dictionary<string, string> GestureName = new()
    {
        ["single"] = "單擊", ["double"] = "雙擊", ["long"] = "長按",
    };

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path) && File.Exists(AppPaths.ExampleConfig))
        {
            File.Copy(AppPaths.ExampleConfig, path);
            Log.Write($"沒有 {Path.GetFileName(path)}，已從 config.example.toml 複製一份，請視需要修改");
        }
        var cfg = new AppConfig();
        if (!File.Exists(path)) return cfg;
        var table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path, Encoding.UTF8))
                    ?? new TomlTable();
        Apply(table, cfg);
        return cfg;
    }

    private static void Apply(TomlTable t, AppConfig cfg)
    {
        if (Table(t, "remote") is { } r)
        {
            cfg.Remote.Name = Str(r, "name", cfg.Remote.Name);
            cfg.Remote.Address = Str(r, "address", cfg.Remote.Address);
            cfg.Remote.ReconnectSeconds = Num(r, "reconnect_seconds", cfg.Remote.ReconnectSeconds);
            cfg.Remote.Transport = Str(r, "transport", cfg.Remote.Transport);
        }
        if (Table(t, "input") is { } i)
        {
            cfg.Input.Enabled = Bool(i, "enabled", cfg.Input.Enabled);
            cfg.Input.DoubleClickMs = Num(i, "double_click_ms", cfg.Input.DoubleClickMs);
            cfg.Input.LongPressMs = Num(i, "long_press_ms", cfg.Input.LongPressMs);
        }
        if (Table(t, "voice") is { } v)
        {
            var vc = cfg.Voice;
            vc.Mode = Str(v, "mode", vc.Mode);
            vc.Hotkey = Str(v, "hotkey", vc.Hotkey);
            vc.HotkeyStyle = Str(v, "hotkey_style", vc.HotkeyStyle);
            vc.SaveWav = Bool(v, "save_wav", vc.SaveWav);
            vc.MinSeconds = Num(v, "min_seconds", vc.MinSeconds);
            if (Table(v, "virtual_mic") is { } vm)
            {
                vc.VirtualMic.Enabled = Bool(vm, "enabled", vc.VirtualMic.Enabled);
                vc.VirtualMic.Playback = Str(vm, "playback", vc.VirtualMic.Playback);
                vc.VirtualMic.Capture = Str(vm, "capture", vc.VirtualMic.Capture);
            }
            if (Table(v, "stt") is { } st)
            {
                vc.Stt.Command = Str(st, "command", vc.Stt.Command);
                vc.Stt.TypeResult = Bool(st, "type_result", vc.Stt.TypeResult);
                vc.Stt.Append = Str(st, "append", vc.Stt.Append);
            }
        }
        if (Table(t, "keys") is { } keys)
            cfg.Keys = NormalizeKeys(keys);
    }

    /// <summary>
    /// 統一成 {鍵名: KeyEntry}。兩種寫法都接受：
    ///   "1" = { run = "notepad", block = true }                  # 只有單擊，直接寫動作
    ///   "1" = { block = true, single = {...}, double = {...}, long = {...} }
    /// </summary>
    public static Dictionary<string, KeyEntry> NormalizeKeys(TomlTable raw)
    {
        var outp = new Dictionary<string, KeyEntry>();
        foreach (var (name, value) in raw)
        {
            if (value is not TomlTable a) continue;
            var entry = new KeyEntry { Block = Bool(a, "block", false) };
            if (Gestures.Any(a.ContainsKey))
            {
                foreach (var g in Gestures)
                    entry.Set(g, a.TryGetValue(g, out var act) && act is TomlTable at ? CleanAction(at) : null);
            }
            else
            {
                entry.Single = CleanAction(a);
            }
            outp[name] = entry;
        }
        return outp;
    }

    private static ActionSpec? CleanAction(TomlTable act)
    {
        foreach (var k in ActionKinds)
        {
            if (act.TryGetValue(k, out var v) && v != null)
            {
                var s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
                if (v is bool b) s = b ? "True" : "False";
                if (s.Length > 0) return new ActionSpec(k, s);
            }
        }
        return null;
    }

    // ---------------- 寫入 ----------------
    public static string Dumps(AppConfig cfg)
    {
        var r = cfg.Remote; var i = cfg.Input; var v = cfg.Voice; var vm = v.VirtualMic; var st = v.Stt;
        var lines = new List<string>
        {
            "# PlayRemote 驅動設定（由設定介面產生；也可以手動編輯，格式說明見 config.example.toml）",
            "",
            "[remote]",
            $"name = {S(r.Name)}",
            $"address = {S(r.Address)}",
            $"reconnect_seconds = {N(r.ReconnectSeconds)}",
            $"transport = {S(r.Transport)}",
            "",
            "[input]",
            $"enabled = {B(i.Enabled)}",
            $"double_click_ms = {N(i.DoubleClickMs)}",
            $"long_press_ms = {N(i.LongPressMs)}",
            "",
            "[voice]",
            $"mode = {S(v.Mode)}",
            $"hotkey = {S(v.Hotkey)}",
            $"hotkey_style = {S(v.HotkeyStyle)}",
            $"save_wav = {B(v.SaveWav)}",
            $"min_seconds = {N(v.MinSeconds)}",
            "",
            "[voice.virtual_mic]",
            $"enabled = {B(vm.Enabled)}",
            $"playback = {S(vm.Playback)}",
            $"capture = {S(vm.Capture)}",
            "",
            "[voice.stt]",
            $"command = {S(st.Command)}",
            $"type_result = {B(st.TypeResult)}",
            $"append = {S(st.Append)}",
            "",
            "[keys]",
        };
        foreach (var (name, e) in cfg.Keys)
        {
            var parts = new List<string> { $"block = {B(e.Block)}" };
            foreach (var g in Gestures)
            {
                var act = e.Get(g);
                if (act != null) parts.Add($"{g} = {{ {act.Kind} = {S(act.Value)} }}");
            }
            if (parts.Count == 1 && !e.Block) continue;
            lines.Add($"{S(name)} = {{ {string.Join(", ", parts)} }}");
        }
        return string.Join("\n", lines) + "\n";
    }

    public static void Save(string path, AppConfig cfg)
    {
        File.WriteAllText(path, Dumps(cfg), new UTF8Encoding(false));
    }

    /// <summary>TOML 基本字串（跳脫 \ " 與控制字元，其他字元原樣保留）。</summary>
    private static string S(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (c < 0x20 || c == 0x7F) sb.Append($"\\u{(int)c:X4}");
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    private static string B(bool b) => b ? "true" : "false";

    private static string N(double d) =>
        d == Math.Floor(d) && Math.Abs(d) < 1e15
            ? ((long)d).ToString(CultureInfo.InvariantCulture)
            : d.ToString("R", CultureInfo.InvariantCulture);

    // ---------------- TOML 取值 ----------------
    private static TomlTable? Table(TomlTable t, string key) =>
        t.TryGetValue(key, out var v) ? v as TomlTable : null;

    private static string Str(TomlTable t, string key, string def) =>
        t.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? def : def;

    private static bool Bool(TomlTable t, string key, bool def) =>
        t.TryGetValue(key, out var v) && v is bool b ? b : def;

    private static double Num(TomlTable t, string key, double def) =>
        t.TryGetValue(key, out var v) ? v switch
        {
            long l => l,
            int n => n,
            double d => d,
            float f => f,
            _ => def,
        } : def;
}

using System.Diagnostics;
using System.Text;
using PlayRemote.Audio;
using PlayRemote.Ble;
using PlayRemote.Win32;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace PlayRemote.Core;

/// <summary>
/// PlayRemote Windows 驅動本體：
///   1. 自動連上遙控器（WinRT BLE），斷線自動重連，讀電量。
///   2. 用 Raw Input 只收 PlayRemote 的按鍵，每個鍵可設單擊 / 雙擊 / 長按三種動作；
///      設 block 的鍵用低階鍵盤 hook 擋掉。
///   3. 語音鍵按住說話（ATVV 1.0），放開後依 [voice] 設定：跑外部辨識指令打字、轉成熱鍵（可搭配虛擬麥克風）、或只存 WAV。
/// </summary>
public sealed class Driver
{
    private readonly AppConfig _cfg;
    private readonly bool _verbose;
    private readonly Dictionary<string, KeyEntry> _keys;
    private readonly HashSet<string> _consumerBlock;
    private readonly LoopThread _loop = new();
    private readonly KeyBlocker _blocker;
    private readonly RawInputListener _listener;
    private readonly GestureDetector _gestures;
    private readonly Dictionary<(int vk, bool down), double> _recentConsumer = [];   // 剛被吞掉的 Consumer 鍵 → 時間
    private List<int> _voiceVks = [];
    private VirtualMic? _vmic;
    private AtvvMic? _mic;
    private CancellationTokenSource? _cts;
    private Task? _bleTask;
    private bool _started;

    public bool Connected { get; private set; }
    public int? Battery { get; private set; }

    /// <summary>(已連線, 電量)；從背景執行緒觸發。</summary>
    public event Action<bool, int?>? StatusChanged;

    /// <summary>(鍵名, 手勢)；從背景執行緒觸發。</summary>
    public event Action<string, string>? KeyFired;

    public Driver(AppConfig cfg, bool verbose = false)
    {
        _cfg = cfg;
        _verbose = verbose;
        _keys = cfg.Input.Enabled ? cfg.Keys : [];
        var consumerNames = KeyNames.ByConsumer.Values.ToHashSet();
        _consumerBlock = _keys.Where(kv => kv.Value.Block && consumerNames.Contains(kv.Key)).Select(kv => kv.Key).ToHashSet();
        var queued = _consumerBlock.Where(KeyNames.NameToVk.ContainsKey).Select(n => KeyNames.NameToVk[n]).ToHashSet();
        _blocker = new KeyBlocker(queued,
            onBlock: verbose ? (vk, down) => Log.Write($"  hook 擋 vk=0x{vk:X2} {(down ? "down" : "up")}") : null);
        _listener = new RawInputListener(OnRemoteEvent,
            onRaw: verbose ? (label, text) => Log.Write($"  raw {label}: {text}") : null)
        {
            ForeignVks = [.. queued],
        };
        _gestures = new GestureDetector(_loop, Fire, cfg.Input.DoubleClickMs, cfg.Input.LongPressMs);
        Directory.CreateDirectory(AppPaths.Captures);
    }

    // ================= 啟動 / 停止 =================
    public void Start()
    {
        if (_started) return;
        _started = true;
        _loop.MessageHandler = (msg, _, lParam) =>
        {
            if (msg == Native.WM_INPUT) _listener.OnInput(lParam);
        };
        _loop.Tick += () =>
        {
            _blocker.Flush();
            _mic?.Tick();
        };
        _loop.Start(() =>
        {
            InitVirtualMic();
            StartInput();
        }, tickMs: 10);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _bleTask = Task.Run(() => BleLoopAsync(ct));
    }

    /// <summary>停止驅動（可從任何執行緒呼叫；會等收尾完成，最多數秒）。</summary>
    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _cts?.Cancel();
        try { _bleTask?.Wait(TimeSpan.FromSeconds(3)); } catch { /* 忽略 */ }
        _loop.Stop(() =>
        {
            _blocker.Stop();
            _listener.Stop();
            if (_vmic != null)
            {
                _vmic.Stop();
                _vmic.RestoreDefault();
                _vmic.Dispose();
                _vmic = null;
            }
        });
    }

    private void InitVirtualMic()
    {
        var vm = _cfg.Voice.VirtualMic;
        if (!vm.Enabled) return;
        try
        {
            var mic = new VirtualMic(vm.Playback, vm.Capture, m => Log.Write($"  vmic: {m}"));
            Log.Write($"虛擬麥克風: {mic.Describe()}");
            if (mic.Available)
            {
                _vmic = mic;
            }
            else
            {
                mic.Dispose();
                Log.Write("虛擬麥克風不可用，語音鍵只會送熱鍵 (請安裝 VB-CABLE，或在 [voice.virtual_mic] 指定正確的裝置名稱)");
            }
        }
        catch (Exception e)
        {
            Log.Write($"虛擬麥克風初始化失敗，語音鍵只會送熱鍵: {e.GetType().Name}: {e.Message}");
        }
    }

    // ================= 按鍵 =================
    private void StartInput()
    {
        _listener.Start(_loop.Hwnd);
        var devs = _listener.Devices;
        Log.Write($"Raw Input: 找到 {devs.Count} 個 PlayRemote HID 裝置" + (devs.Count > 0 ? "" : " (遙控器還沒連上 Windows?)"));
        if (_keys.Values.Any(e => e.Block))
        {
            _blocker.Start();
            var kbKeys = _keys.Where(kv => kv.Value.Block && !_consumerBlock.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            var cons = _consumerBlock.OrderBy(x => x, StringComparer.Ordinal).ToList();
            Log.Write($"已安裝鍵盤 hook。Consumer 鍵先擋後補: {(cons.Count > 0 ? Fmt(cons) : "無")}；" +
                      $"鍵盤鍵只擋自動重複 (第一下會漏): {(kbKeys.Count > 0 ? Fmt(kbKeys) : "無")}");
        }
    }

    private static string Fmt(IEnumerable<string> names) => "[" + string.Join(", ", names.Select(n => $"'{n}'")) + "]";

    private void OnRemoteEvent(RemoteEvent ev)
    {
        if (ev.Kind == "move") return;
        if (!ev.FromRemote)                          // 被攔的 VK 從別的裝置來
        {
            if (_recentConsumer.TryGetValue((ev.VKey, ev.Down), out var t) && Mono.Now - t < 0.2)
                return;                              // 其實是遙控器 Consumer 鍵翻譯出來的鍵盤事件（hDevice 空），忽略
            if (_verbose) Log.Write($"  實體鍵盤 {ev.Detail}，補送");
            _blocker.Replay(ev.VKey, ev.Down);
            return;
        }
        _keys.TryGetValue(ev.Name, out var entry);
        if (ev.Kind == "key" && ev.VKey != 0)
        {
            if (_blocker.Queued.Contains(ev.VKey))   // Consumer 鍵：先擋後補
            {
                if (entry is { Block: true })
                {
                    _recentConsumer[(ev.VKey, ev.Down)] = Mono.Now;
                    _blocker.Consume(ev.VKey, ev.Down);
                }
                else
                {
                    _blocker.Replay(ev.VKey, ev.Down);
                }
            }
            else if (entry is { Block: true })       // 鍵盤鍵：登記，擋自動重複
            {
                _blocker.Expect(ev.VKey, ev.Down);
            }
        }
        if (_verbose || (ev.Kind == "key" && ev.Down) || ev.Kind == "wheel")
            Log.Write($"鍵 {ev.Name} {(ev.Down ? "按下" : "放開")}" + (entry != null ? "" : " (未設定，照常傳給系統)"));
        if (entry == null) return;
        if (ev.Kind == "wheel") _gestures.Instant(ev.Name, entry);
        else if (ev.Down) _gestures.Down(ev.Name, entry);
        else _gestures.Up(ev.Name, entry);
    }

    private void Fire(string name, KeyEntry entry, string gesture)
    {
        var action = entry.Get(gesture);
        var label = ConfigStore.GestureName[gesture];
        try { KeyFired?.Invoke(name, gesture); } catch { /* 忽略 */ }
        if (action == null)
        {
            Log.Write($"  {name} {label}: 未設定動作" + (entry.Block ? "，已擋掉" : ""));
            return;
        }
        try
        {
            switch (action.Kind)
            {
                case "run":
                    Log.Write($"  {name} {label} → 執行: {action.Value}");
                    WinIO.Run(action.Value);
                    break;
                case "keys":
                    Log.Write($"  {name} {label} → 送鍵: {action.Value}");
                    WinIO.SendKeys(action.Value);
                    break;
                case "text":
                    Log.Write($"  {name} {label} → 打字: '{action.Value}'");
                    WinIO.TypeText(action.Value);
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Write($"  動作 {name} {label} 失敗: {e.Message}");
        }
    }

    // ================= 語音 =================
    private VoiceConfig Voice => _cfg.Voice;

    private void OnVoicePress()
    {
        var mode = Voice.Mode;
        Log.Write($"語音鍵按下 ({mode})");
        if (mode != "hotkey") return;
        if (_vmic != null)
        {
            _vmic.SetDefault();          // 先切預設麥克風，App 收到熱鍵開始錄音時才會錄到虛擬麥克風
            Thread.Sleep(50);
        }
        try
        {
            _voiceVks = WinIO.ParseCombo(Voice.Hotkey);
        }
        catch (ArgumentException e)
        {
            Log.Write($"  hotkey 設定錯誤: {e.Message}");
            return;
        }
        if (Voice.HotkeyStyle == "tap") WinIO.SendKeys(Voice.Hotkey);
        else WinIO.KeyDown(_voiceVks);
    }

    private void OnVoiceRelease()
    {
        if (Voice.Mode == "hotkey" && _voiceVks.Count > 0)
        {
            if (Voice.HotkeyStyle == "tap") WinIO.SendKeys(Voice.Hotkey);
            else WinIO.KeyUp(_voiceVks);
            _voiceVks = [];
        }
        if (_vmic != null)
        {
            // 留一點時間讓最後幾幀播完、App 停止錄音，再切回原本的麥克風
            _loop.Delay(800, () =>
            {
                _vmic?.Stop();
                _vmic?.RestoreDefault();
            });
        }
    }

    private void OnPcm(byte[] chunk, int rate)
    {
        if (_vmic != null && Voice.Mode == "hotkey")
        {
            _vmic.Start(rate);
            _vmic.Write(chunk);
        }
    }

    private void OnUtterance(byte[] pcm, int rate)
    {
        double secs = pcm.Length / 2.0 / rate;
        if (secs < Voice.MinSeconds)
        {
            Log.Write($"語音太短 ({secs:F1}s)，忽略");
            return;
        }
        bool builtin = Voice.Mode == "builtin" && !string.IsNullOrWhiteSpace(Voice.Stt.Command);
        if (!Voice.SaveWav && !builtin) return;
        var outPath = Path.Combine(AppPaths.Captures, $"voice-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
        WriteWav(outPath, pcm, rate);
        Log.Write($"錄音 {secs:F1}s → {Path.GetFileName(outPath)}");
        if (builtin) _ = Task.Run(() => TranscribeAsync(outPath));
    }

    private static void WriteWav(string path, byte[] pcm, int rate)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8);
        bw.Write(36 + pcm.Length);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);          // PCM
        bw.Write((short)1);          // mono
        bw.Write(rate);
        bw.Write(rate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(pcm.Length);
        bw.Write(pcm);
    }

    private async Task TranscribeAsync(string wav)
    {
        var cmd = Voice.Stt.Command.Replace("{wav}", wav);
        Log.Write($"辨識中: {cmd}");
        var sw = Stopwatch.StartNew();
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", "/s /c \"" + cmd + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppPaths.Here,
            };
            using var proc = Process.Start(psi)!;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            var text = (await outTask).Trim();
            var err = (await errTask).Trim();
            if (proc.ExitCode != 0)
            {
                Log.Write($"辨識指令失敗 (code {proc.ExitCode}): {(err.Length > 300 ? err[..300] : err)}");
                return;
            }
            Log.Write($"辨識結果 ({sw.Elapsed.TotalSeconds:F1}s): '{text}'");
            if (text.Length > 0 && Voice.Stt.TypeResult)
            {
                WinIO.TypeText(text);
                if (!string.IsNullOrEmpty(Voice.Stt.Append)) WinIO.SendKeys(Voice.Stt.Append);
            }
            if (!Voice.SaveWav) File.Delete(wav);
        }
        catch (Exception e)
        {
            Log.Write($"辨識失敗: {e.Message}");
        }
    }

    // ================= 連線 =================
    private void NotifyStatus()
    {
        try { StatusChanged?.Invoke(Connected, Battery); } catch { /* 忽略 */ }
    }

    private void OnBattery(byte[] data)
    {
        if (data.Length > 0 && data[0] != Battery)
        {
            Battery = data[0];
            Log.Write($"電量 {Battery}%");
            NotifyStatus();
        }
    }

    private async Task BleLoopAsync(CancellationToken ct)
    {
        var rc = _cfg.Remote;
        var retry = TimeSpan.FromSeconds(Math.Max(1, rc.ReconnectSeconds));
        while (!ct.IsCancellationRequested)
        {
            ulong? addr = null;
            if (string.IsNullOrWhiteSpace(rc.Address))
            {
                try { addr = await BleRemote.FindPairedAddressAsync(rc.Name); }
                catch (Exception e) { Log.Write($"列出已配對裝置失敗: {e.Message}"); }
                if (addr == null)
                {
                    Log.Write($"已配對的藍牙裝置裡找不到 '{rc.Name}'，請先在「設定 → 藍牙與裝置」配對；{retry.TotalSeconds:F0} 秒後再找");
                    if (!await SleepAsync(retry, ct)) break;
                    continue;
                }
            }
            else if (BleRemote.TryParseAddress(rc.Address, out var parsed))
            {
                addr = parsed;
            }
            else
            {
                Log.Write($"[remote] address 格式錯誤: {rc.Address}（應為 AA:BB:CC:DD:EE:FF）");
                if (!await SleepAsync(retry, ct)) break;
                continue;
            }

            BleRemote? remote = null;
            try
            {
                Log.Write($"連線 {BleRemote.FormatAddress(addr.Value)} ...");
                remote = await BleRemote.ConnectAsync(addr.Value, TimeSpan.FromSeconds(20), ct);
                Connected = true;
                NotifyStatus();
                Log.Write("已連線，送 GET_CAPS 1.0 (語音鍵: 按住說話)");
                var mic = new AtvvMic(OnUtterance, OnVoicePress, OnVoiceRelease, m => Log.Write($"  mic: {m}"), OnPcm);
                _loop.Post(() => _mic = mic);
                await remote.SubscribeAsync(remote.Find(AtvvMic.AtvvCtl)!, d => _loop.Post(() => mic.OnCtl(d)));
                await remote.SubscribeAsync(remote.Find(AtvvMic.AtvvRx)!, d => _loop.Post(() => mic.OnAudio(d)));
                await remote.WriteWithoutResponseAsync(remote.Find(AtvvMic.AtvvTx)!, AtvvMic.GetCapsCommand());
                Log.Write("  mic: 已送 GET_CAPS 1.0 codecs=0x03 (遙控器會在 ~15 秒內回覆，之後語音鍵是按住說話)");
                try
                {
                    var bat = remote.Find(GattCharacteristicUuids.BatteryLevel)
                              ?? throw new IOException("找不到電量特徵值");
                    OnBattery(await remote.ReadAsync(bat));
                    await remote.SubscribeAsync(bat, d => OnBattery(d));
                }
                catch (Exception e)
                {
                    Log.Write($"  讀電量失敗: {e.Message}");
                }
                if (_listener.Devices.Count == 0)
                {
                    _loop.Post(() =>
                    {
                        _listener.ListDevices();
                        Log.Write($"Raw Input: 現在找到 {_listener.Devices.Count} 個 PlayRemote HID 裝置");
                    });
                }
                while (remote.IsConnected && !ct.IsCancellationRequested)
                    await Task.Delay(100, ct);
                Log.Write(ct.IsCancellationRequested ? "停止驅動，斷開連線" : "遙控器斷線");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Log.Write("停止驅動，斷開連線");
            }
            catch (Exception e)
            {
                var msg = e.Message.Length > 120 ? e.Message[..120] : e.Message;
                Log.Write($"連線失敗: {e.GetType().Name}: {msg}");
            }
            finally
            {
                Connected = false;
                Battery = null;
                NotifyStatus();
                _loop.Post(() => _mic = null);
                remote?.Dispose();
            }
            if (!await SleepAsync(retry, ct)) break;
        }
    }

    private static async Task<bool> SleepAsync(TimeSpan t, CancellationToken ct)
    {
        try
        {
            await Task.Delay(t, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

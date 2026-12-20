using PlayRemote.Core;

namespace PlayRemote.Ble;

/// <summary>IMA ADPCM 解碼（高 nibble 先）。</summary>
internal sealed class ImaAdpcm
{
    private static readonly int[] StepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230,
        253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963,
        1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327,
        3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442,
        11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794,
        32767,
    ];
    private static readonly int[] IndexTable = [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];

    private int _pred;
    private int _index;

    public void Reset(int pred, int index)
    {
        _pred = pred;
        _index = Math.Clamp(index, 0, 88);
    }

    private short DecodeNibble(int n)
    {
        int step = StepTable[_index];
        int diff = step >> 3;
        if ((n & 4) != 0) diff += step;
        if ((n & 2) != 0) diff += step >> 1;
        if ((n & 1) != 0) diff += step >> 2;
        _pred = (n & 8) != 0 ? _pred - diff : _pred + diff;
        _pred = Math.Clamp(_pred, -32768, 32767);
        _index = Math.Clamp(_index + IndexTable[n], 0, 88);
        return (short)_pred;
    }

    /// <summary>解一筆 0.4 格式（有表頭）的音訊通知，回傳 16-bit little-endian PCM。</summary>
    public byte[] DecodeFrame(byte[] frame)
    {
        if (frame.Length < 6) return [];
        short pred = (short)((frame[3] << 8) | frame[4]);       // seq(2,BE) id(1) pred(2,BE signed) step(1)
        Reset(pred, frame[5]);
        return DecodeRaw(frame.AsSpan(6));
    }

    /// <summary>解純 ADPCM 位元組（1.0 格式），狀態延續不重設。</summary>
    public byte[] DecodeRaw(ReadOnlySpan<byte> data)
    {
        var outp = new byte[data.Length * 4];
        int o = 0;
        foreach (var b in data)
        {
            short s1 = DecodeNibble(b >> 4);
            short s2 = DecodeNibble(b & 0x0F);
            outp[o++] = (byte)s1; outp[o++] = (byte)(s1 >> 8);
            outp[o++] = (byte)s2; outp[o++] = (byte)(s2 >> 8);
        }
        return outp;
    }
}

/// <summary>把 0.4（有表頭）和 1.0（無表頭 + AUDIO_SYNC）兩種幀格式都解成 PCM。</summary>
internal sealed class StreamDecoder
{
    public const int DefaultRate = 8000;
    private readonly ImaAdpcm _dec = new();
    private readonly MemoryStream _pcm = new();

    public int Rate { get; private set; } = DefaultRate;

    public void OnStart(byte codec)
    {
        Rate = AtvvMic.CodecRate(codec);
        _dec.Reset(0, 0);
    }

    public void OnSync(byte[] msg)
    {
        if (msg.Length >= 7)
            _dec.Reset((short)((msg[4] << 8) | msg[5]), msg[6]);
    }

    public byte[] OnFrame(byte[] frame)
    {
        var chunk = frame.Length == 134 ? _dec.DecodeFrame(frame) : _dec.DecodeRaw(frame);
        _pcm.Write(chunk);
        return chunk;
    }

    public byte[] Take()
    {
        var pcm = _pcm.ToArray();
        _pcm.SetLength(0);
        return pcm;
    }
}

/// <summary>
/// Google ATVV 協定的麥克風（1.0 模式 Hold-To-Talk）。只在 Driver 的迴圈執行緒上呼叫。
///
/// OnPress()                收到 AUDIO_START（語音鍵按下）
/// OnRelease()              放開（AUDIO_STOP，或 FrameGapEnd 秒沒幀）
/// OnUtterance(pcm, rate)   一段完整錄音（16-bit mono little-endian）
/// OnPcm(chunk, rate)       每收到一幀就給解好的 PCM（串流用，例如灌進虛擬麥克風）
///
/// 兩種幀格式（詳見 NOTES.md）：
///   0.4: 每筆 134 bytes = seq(2,BE) id(1) pred(2,BE signed) step(1) + 128 bytes IMA ADPCM，8 kHz，每幀重設解碼器。
///   1.0: 每筆 128 bytes 純 IMA ADPCM，8 或 16 kHz 依 AUDIO_START 的 codec，解碼器狀態跨幀延續，
///        每 20 幀一筆 AUDIO_SYNC `0a codec seq(2) pred(2) step(1)` 可用來重設。
/// </summary>
internal sealed class AtvvMic
{
    public static readonly Guid AtvvTx = Guid.Parse("ab5e0002-5a21-4f05-bc7d-af01f617b664");   // 主機 → 遙控器 指令
    public static readonly Guid AtvvRx = Guid.Parse("ab5e0003-5a21-4f05-bc7d-af01f617b664");   // 音訊資料
    public static readonly Guid AtvvCtl = Guid.Parse("ab5e0004-5a21-4f05-bc7d-af01f617b664");  // 控制訊息
    public const double FrameGapEnd = 0.5;                                                       // 超過這麼久沒幀就當作放開

    private static readonly Dictionary<int, string> CtlNames = new()
    {
        [0x00] = "AUDIO_STOP", [0x04] = "AUDIO_START", [0x07] = "(廠商自訂 07)", [0x08] = "START_SEARCH",
        [0x0A] = "AUDIO_SYNC", [0x0B] = "CAPS_RESP", [0x0C] = "MIC_OPEN_ERROR",
    };
    private static readonly Dictionary<int, string> StopReason = new()
    {
        [0x00] = "MIC_CLOSE", [0x02] = "HTT 放開", [0x04] = "即將有新串流", [0x08] = "傳輸逾時", [0x10] = "通知被關閉",
    };

    public static int CodecRate(int codec) => codec switch { 0x01 => 8000, 0x02 => 16000, _ => StreamDecoder.DefaultRate };

    /// <summary>ATVV 1.0 GET_CAPS: version 1.0, reserved, codecs（bit0 8k、bit1 16k），互動模式 PTT|HTT。</summary>
    public static byte[] GetCapsCommand(byte codecs = 0x03) => [0x0A, 0x01, 0x00, 0x00, codecs, 0x03];

    private readonly Action<byte[], int>? _onUtterance;
    private readonly Action _onPress;
    private readonly Action _onRelease;
    private readonly Action<string> _log;
    private readonly Action<byte[], int>? _onPcm;
    private readonly StreamDecoder _dec = new();
    private List<(int seq, int frames)> _syncs = [];
    private List<double> _arrivals = [];
    private bool _active;
    private int _frames;
    private double? _lastFrame;
    private byte _lastCodec = 0x01;

    public byte[]? Caps { get; private set; }

    public AtvvMic(Action<byte[], int>? onUtterance, Action? onPress, Action? onRelease, Action<string> log,
        Action<byte[], int>? onPcm)
    {
        _onUtterance = onUtterance;
        _onPress = onPress ?? (() => { });
        _onRelease = onRelease ?? (() => { });
        _log = log;
        _onPcm = onPcm;
    }

    /// <summary>定期呼叫，用來偵測「沒幀了」。</summary>
    public void Tick()
    {
        if (_active && _lastFrame is { } t && Mono.Now - t > FrameGapEnd)
            Finish("沒有新幀");
    }

    public void OnCtl(byte[] data)
    {
        if (data.Length == 0) return;
        int op = data[0];
        switch (op)
        {
            case 0x04 when data.Length >= 4:
                if (_active) Finish("新的 AUDIO_START");
                _active = true;
                _frames = 0;
                _lastFrame = Mono.Now;
                _syncs = [];
                _arrivals = [];
                _lastCodec = data[2];
                _dec.OnStart(data[2]);
                _log($"按下 (codec {CodecRate(data[2])} Hz, stream {data[3]})");
                _onPress();
                break;
            case 0x00:
                var reason = data.Length > 1 ? StopReason.GetValueOrDefault(data[1], $"0x{data[1]:x}") : "0.4 格式";
                if (_active) Finish($"AUDIO_STOP ({reason})");
                break;
            case 0x0A:
                _dec.OnSync(data);
                if (data.Length >= 4) _syncs.Add(((data[2] << 8) | data[3], _frames));
                break;
            case 0x0B:
                Caps = data;
                if (data.Length >= 7 && data[1] == 0x01 && data[2] == 0x00)
                {
                    var model = data[4] switch { 0x00 => "On-request", 0x01 => "PTT", 0x03 => "HTT", _ => $"0x{data[4]:x}" };
                    _log($"CAPS_RESP: 1.0 版, codecs=0x{data[3]:x2}, 互動模式={model}, 幀={(data[5] << 8) | data[6]}");
                }
                else
                {
                    _log($"CAPS_RESP: {Hex(data)} (0.4 版)");
                }
                break;
            case 0x0C:
                _log($"MIC_OPEN_ERROR {Convert.ToHexString(data, 1, Math.Min(2, data.Length - 1)).ToLowerInvariant()}");
                break;
            default:
                _log($"CTL {Hex(data)} {CtlNames.GetValueOrDefault(op, "?")}");
                break;
        }
    }

    public void OnAudio(byte[] data)
    {
        if (!_active)       // AUDIO_START 晚到或 STOP 早到；先當作開始，取樣率沿用上次
        {
            _active = true;
            _frames = 0;
            _dec.OnStart(data.Length == 134 ? (byte)0x01 : _lastCodec);
            _onPress();
        }
        _frames++;
        _lastFrame = Mono.Now;
        _arrivals.Add(_lastFrame.Value);
        var chunk = _dec.OnFrame(data);
        if (_onPcm != null && chunk.Length > 0) _onPcm(chunk, _dec.Rate);
    }

    private void Finish(string why)
    {
        _active = false;
        var pcm = _dec.Take();
        double secs = pcm.Length / 2.0 / _dec.Rate;
        _log($"放開 ({why})：{_frames} 幀, {secs:F1} 秒 @ {_dec.Rate} Hz");
        if (_arrivals.Count >= 10)
        {
            var gaps = _arrivals.Zip(_arrivals.Skip(1), (a, b) => (b - a) * 1000).OrderBy(g => g).ToList();
            int n = gaps.Count;
            int burst = gaps.Count(g => g < 3);
            _log($"  幀到達間隔 ms：10%={gaps[n / 10]:F1} 中位={gaps[n / 2]:F1} 90%={gaps[n * 9 / 10]:F1} " +
                 $"最大={gaps[^1]:F0}；同批到達(<3ms) {burst}/{n}");
        }
        if (_syncs.Count >= 2)
        {
            var (s0, f0) = _syncs[0];
            var (s1, f1) = _syncs[^1];
            _log($"  SYNC {_syncs.Count} 筆：遙控器 seq {s0}→{s1}（差 {s1 - s0}），同區間本地收到 {f1 - f0} 幀");
        }
        _onRelease();
        if (pcm.Length > 0) _onUtterance?.Invoke(pcm, _dec.Rate);
    }

    private static string Hex(byte[] b) => string.Join(' ', b.Select(x => x.ToString("x2")));
}

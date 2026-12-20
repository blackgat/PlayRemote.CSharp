using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PlayRemote.Audio;

/// <summary>
/// 把遙控器的聲音變成 Windows 的麥克風。
///
/// 需要一條「虛擬音訊線」（例如 VB-CABLE）：把解碼後的 PCM 播到它的播放端（CABLE Input），
/// Windows 就會在它的錄音端（CABLE Output）聽到同樣的聲音。語音鍵按下時把系統預設麥克風切成 CABLE Output，
/// 用預設麥克風的語音輸入 App 就會直接錄到遙控器的聲音；放開後切回原本的麥克風。
///
/// 播放端用裝置自己的混音格式開（WASAPI 共用模式），遙控器的 16 kHz 在這裡線性內插升頻。
/// 音訊先放進緩衝區，由 WASAPI 的播放執行緒拉走，不會卡住 BLE 的通知執行緒。
/// </summary>
internal sealed class VirtualMic : IDisposable
{
    private readonly string _playbackName;
    private readonly string _captureName;
    private readonly Action<string> _log;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly List<MMDevice> _outCandidates;
    private readonly string? _captureId;
    private WasapiOut? _out;
    private PcmFeed? _feed;
    private int _inRate;
    private int _outRate;
    private float _last;
    private bool _failed;
    private string? _savedDefault;

    public VirtualMic(string playbackName, string captureName, Action<string> log)
    {
        _playbackName = playbackName;
        _captureName = captureName;
        _log = log;
        _outCandidates = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Where(d => d.FriendlyName.Contains(playbackName, StringComparison.OrdinalIgnoreCase)).ToList();
        _captureId = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName.Contains(captureName, StringComparison.OrdinalIgnoreCase))?.ID;
    }

    public bool Available => _outCandidates.Count > 0 && _captureId != null;

    public int Underruns => _feed?.Underruns ?? 0;

    public string Describe()
    {
        string outDesc = "找不到";
        if (_outCandidates.Count > 0)
        {
            var d = _outCandidates[0];
            int rate = 0;
            try { rate = d.AudioClient.MixFormat.SampleRate; } catch { /* 忽略 */ }
            outDesc = $"{d.FriendlyName} (WASAPI, {rate} Hz)";
        }
        return $"播放端 [{_playbackName}] → {outDesc}; 錄音端 [{_captureName}] → {_captureId ?? "找不到"}";
    }

    // ---- 預設麥克風切換 ----
    public void SetDefault()
    {
        if (_captureId == null) return;
        try
        {
            var cur = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID;
            if (string.Equals(cur, _captureId, StringComparison.OrdinalIgnoreCase)) return;
            _savedDefault = cur;
            PolicyConfig.SetDefaultForAllRoles(_captureId);
            _log("預設麥克風 → 虛擬麥克風");
        }
        catch (Exception e)
        {
            _log($"切換預設麥克風失敗: {e.Message}");
        }
    }

    public void RestoreDefault()
    {
        if (_savedDefault == null) return;
        try
        {
            PolicyConfig.SetDefaultForAllRoles(_savedDefault);
            _log("預設麥克風已切回原本的");
        }
        catch (Exception e)
        {
            _log($"還原預設麥克風失敗: {e.Message}");
        }
        finally
        {
            _savedDefault = null;
        }
    }

    // ---- 音訊串流 ----
    /// <summary>開啟播放端（以裝置混音格式）；已開且輸入取樣率相同就直接回傳。</summary>
    public void Start(int rate)
    {
        if (_out != null && _inRate == rate) return;
        if (_failed) return;
        Close();
        _inRate = rate;
        _last = 0;
        Exception? lastErr = null;
        foreach (var dev in _outCandidates)
        {
            try
            {
                var mix = dev.AudioClient.MixFormat;
                var feed = new PcmFeed(mix.SampleRate, mix.Channels);
                var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 30);
                o.Init(feed);
                o.Play();
                _out = o;
                _feed = feed;
                _outRate = mix.SampleRate;
                _log($"虛擬麥克風播放端已開: {dev.FriendlyName} @ {_outRate} Hz x{mix.Channels} (輸入 {rate} Hz)");
                return;
            }
            catch (Exception e)
            {
                lastErr = e;
            }
        }
        _failed = true;
        _log($"開啟虛擬麥克風播放端失敗 (這段語音不再重試): {lastErr?.Message}");
    }

    public void Write(byte[] pcm)
    {
        var feed = _feed;
        if (_out == null || feed == null || pcm.Length < 2) return;
        int n = pcm.Length / 2;
        var x = new float[n];
        for (int i = 0; i < n; i++)
            x[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) / 32768f;
        if (_outRate != _inRate)
        {
            int nOut = (int)Math.Round(n * (double)_outRate / _inRate);
            if (nOut <= 0) return;
            // xs = [上一塊的最後一個取樣] + x，接上避免接縫；在 xs 的索引空間 (0..n) 線性內插
            var xs = new float[n + 1];
            xs[0] = _last;
            Array.Copy(x, 0, xs, 1, n);
            var y = new float[nOut];
            double stepLen = (double)n / nOut;
            for (int k = 0; k < nOut; k++)
            {
                double pos = (k + 1) * stepLen;
                int i0 = Math.Min((int)Math.Floor(pos), n);
                int i1 = Math.Min(i0 + 1, n);
                double frac = pos - i0;
                y[k] = (float)(xs[i0] + (xs[i1] - xs[i0]) * frac);
            }
            x = y;
        }
        _last = x[^1];
        feed.Add(x);
    }

    private void Close()
    {
        if (_out != null)
        {
            try
            {
                _out.Stop();
                _out.Dispose();
            }
            catch { /* 忽略 */ }
            _out = null;
        }
        _feed = null;
    }

    public void Stop()
    {
        Close();
        _failed = false;
    }

    public void Dispose()
    {
        Stop();
        foreach (var d in _outCandidates) d.Dispose();
        _enumerator.Dispose();
    }

    /// <summary>WASAPI 拉資料用的緩衝：mono float 進，依裝置聲道數複製輸出；開始前先累積約 60 ms 避免斷音。</summary>
    private sealed class PcmFeed : IWaveProvider
    {
        private readonly object _lock = new();
        private float[] _buf = new float[48000];
        private int _head;
        private int _count;
        private readonly int _prebuf;
        private bool _primed;

        public WaveFormat WaveFormat { get; }
        public int Underruns { get; private set; }

        public PcmFeed(int rate, int channels)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
            _prebuf = (int)(rate * 0.06);
        }

        public void Add(float[] x)
        {
            lock (_lock)
            {
                if (_count + x.Length > _buf.Length)
                {
                    var nb = new float[Math.Max(_buf.Length * 2, _count + x.Length)];
                    for (int i = 0; i < _count; i++) nb[i] = _buf[(_head + i) % _buf.Length];
                    _buf = nb;
                    _head = 0;
                }
                for (int i = 0; i < x.Length; i++)
                    _buf[(_head + _count + i) % _buf.Length] = x[i];
                _count += x.Length;
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int ch = WaveFormat.Channels;
            int frames = count / (4 * ch);
            var outSpan = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, frames * 4 * ch));
            int n = 0;
            bool primed;
            lock (_lock)
            {
                if (!_primed && _count >= _prebuf) _primed = true;
                primed = _primed;
                if (_primed)
                {
                    n = Math.Min(frames, _count);
                    for (int i = 0; i < n; i++)
                    {
                        float v = _buf[(_head + i) % _buf.Length];
                        for (int c = 0; c < ch; c++) outSpan[i * ch + c] = v;
                    }
                    _head = (_head + n) % _buf.Length;
                    _count -= n;
                }
            }
            outSpan[(n * ch)..].Clear();
            if (primed && n == 0) Underruns++;
            return frames * 4 * ch;
        }
    }
}

/// <summary>未公開的 IPolicyConfig 介面：設定系統預設音訊端點（pycaw 用的同一個）。</summary>
internal static class PolicyConfig
{
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility(IntPtr a, int b);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class CPolicyConfigClient;

    public static void SetDefaultForAllRoles(string deviceId)
    {
        var pc = (IPolicyConfig)new CPolicyConfigClient();
        try
        {
            foreach (var role in new[] { 0, 1, 2 })        // eConsole, eMultimedia, eCommunications
                Marshal.ThrowExceptionForHR(pc.SetDefaultEndpoint(deviceId, role));
        }
        finally
        {
            Marshal.ReleaseComObject(pc);
        }
    }
}

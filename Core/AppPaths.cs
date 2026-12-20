namespace PlayRemote.Core;

/// <summary>設定檔、記錄檔與 captures/ 都放在 exe 旁邊（與 Python 打包版相同）。</summary>
public static class AppPaths
{
    public static string Here { get; } = AppContext.BaseDirectory;
    public static string Config => Path.Combine(Here, "config.toml");
    public static string ExampleConfig => Path.Combine(Here, "config.example.toml");
    public static string Captures => Path.Combine(Here, "captures");
    public static string LogFile => Path.Combine(Here, "playremote.log");
    public static string Asset(string name) => Path.Combine(Here, "assets", name);
}

/// <summary>單調時鐘（秒），對應 Python 的 time.monotonic()。</summary>
public static class Mono
{
    public static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
}

public static class Log
{
    /// <summary>GUI 可以訂閱，接收每一行（已含時間）。</summary>
    public static event Action<string>? Line;

    public static void Write(string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {msg}";
        try { Console.WriteLine(line); } catch { /* 沒有主控台 */ }
        var handlers = Line;
        if (handlers == null) return;
        foreach (Action<string> h in handlers.GetInvocationList())
        {
            try { h(line); } catch { /* 忽略 */ }
        }
    }
}

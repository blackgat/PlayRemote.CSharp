using System.Text;
using PlayRemote.Core;
using PlayRemote.UI;
using PlayRemote.Win32;

namespace PlayRemote;

internal static class Program
{
    /// <summary>
    ///   PlayRemote.exe [--tray]                    設定視窗 + 系統匣（--tray: 啟動時只顯示系統匣）
    ///   PlayRemote.exe --cli [-v] [--config 路徑]   命令列驅動（開一個主控台視窗，Ctrl+C 結束；-v 印出所有原始事件）
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        bool tray = args.Contains("--tray");
        bool cli = args.Contains("--cli");
        bool verbose = args.Contains("-v") || args.Contains("--verbose");
        var cfgIdx = Array.IndexOf(args, "--config");
        var configPath = cfgIdx >= 0 && cfgIdx + 1 < args.Length ? Path.GetFullPath(args[cfgIdx + 1]) : AppPaths.Config;

        using var mutex = new Mutex(true, @"Local\PlayRemote.Driver.SingleInstance", out bool first);
        if (!first)
        {
            // 兩份同時跑會裝兩個鍵盤 hook、動作觸發兩次
            MessageBox.Show("PlayRemote 已經在執行中（請看系統匣圖示）。", "PlayRemote",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        return cli ? RunCli(configPath, verbose) : RunGui(configPath, tray);
    }

    private static int RunGui(string configPath, bool tray)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(tray, configPath));
        return 0;
    }

    private static int RunCli(string configPath, bool verbose)
    {
        Native.AllocConsole();
        Console.OutputEncoding = Encoding.UTF8;
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        Console.Title = "PlayRemote driver";
        AppConfig cfg;
        try
        {
            cfg = ConfigStore.Load(configPath);
        }
        catch (Exception e)
        {
            Log.Write($"讀取設定檔失敗: {e.Message}");
            Console.ReadKey();
            return 2;
        }
        var drv = new Driver(cfg, verbose);
        using var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            done.Set();
        };
        try
        {
            drv.Start();
        }
        catch (Exception e)
        {
            Log.Write($"驅動啟動失敗: {e.GetType().Name}: {e.Message}");
            Console.ReadKey();
            return 3;
        }
        Log.Write("驅動已啟動，Ctrl+C 結束。");
        done.Wait();
        drv.Stop();
        Log.Write("結束。");
        return 0;
    }
}

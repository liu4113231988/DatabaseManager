using Avalonia;
using System;
using System.Linq;

namespace DatabaseManager.UiEval;

sealed class Program
{
    /// <summary>自检模式：逐主题渲染截图并输出日志后退出。</summary>
    public static bool SelfCheckRequested;

    /// <summary>AOT 启动冒烟：显示主窗口后写日志并自动退出。</summary>
    public static bool AotSmokeRequested;

    public static string[] Args = Array.Empty<string>();

    [STAThread]
    public static int Main(string[] args)
    {
        Args = args;
        SelfCheckRequested = args.Any(a => string.Equals(a, "--selfcheck", StringComparison.OrdinalIgnoreCase));
        AotSmokeRequested = args.Any(a => string.Equals(a, "--aot-smoke", StringComparison.OrdinalIgnoreCase));

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return Environment.ExitCode;
        }
        catch (Exception ex)
        {
            WriteFatal(ex);
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static void WriteFatal(Exception ex)
    {
        try
        {
            string? outPath = EvalPaths.ArgValue(Args, "--out");
            string file = outPath ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ui-eval-fatal.log");
            System.IO.File.AppendAllText(file, $"[{DateTime.Now:O}] FATAL {ex}\n");
        }
        catch
        {
            // 日志写入失败时保持原始退出码即可。
        }
    }
}

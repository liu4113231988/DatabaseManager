using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls.ApplicationLifetimes;

namespace DatabaseManager.UiEval;

/// <summary>AOT 启动冒烟：主窗口成功打开即视为启动通过，写日志后退出。</summary>
internal static class AotSmoke
{
    public static void Complete(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var log = new StringBuilder();
        try
        {
            var semi = typeof(Semi.Avalonia.SemiTheme).Assembly.GetName();
            var ursa = typeof(Ursa.Controls.MessageBox).Assembly.GetName();

            log.AppendLine($"time={DateTimeOffset.Now:O}");
            log.AppendLine($"os={Environment.OSVersion} arch={RuntimeInformation.ProcessArchitecture} x64={Environment.Is64BitProcess}");
            log.AppendLine($"runtime={Environment.Version} dynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
            log.AppendLine($"assembly={semi.Name} {semi.Version}");
            log.AppendLine($"assembly={ursa.Name} {ursa.Version}");
            log.AppendLine($"theme={Semi.Avalonia.SemiTheme.NightSky.Key}");
            log.AppendLine("window=shown");
            log.AppendLine("result=PASS");

            string? outFile = EvalPaths.ArgValue(Program.Args, "--out")
                              ?? Path.Combine(EvalPaths.OutputDirectory(), "aot-launch.log");
            Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
            File.WriteAllText(outFile, log.ToString());
        }
        catch (Exception ex)
        {
            log.AppendLine("result=FAIL");
            log.AppendLine(ex.ToString());
            try
            {
                string file = EvalPaths.ArgValue(Program.Args, "--out")
                              ?? Path.Combine(EvalPaths.OutputDirectory(), "aot-launch.log");
                File.WriteAllText(file, log.ToString());
            }
            catch
            {
                // 日志失败不影响退出。
            }
            Environment.ExitCode = 1;
        }
        finally
        {
            try { desktop.Shutdown(Environment.ExitCode); } catch { /* ignore */ }
        }
    }
}

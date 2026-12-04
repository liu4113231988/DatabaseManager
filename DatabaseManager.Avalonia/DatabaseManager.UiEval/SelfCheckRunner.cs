using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.UiEval.Pages;
using DatabaseManager.UiEval.Views;

namespace DatabaseManager.UiEval;

internal sealed record SelfCheckReport(int ScreenshotCount, int FailureCount, TimeSpan Elapsed, string LogPath);

/// <summary>
/// 逐主题渲染截图：每个主题渲染画廊 / DataGrid / TreeDataGrid 许可说明 / Ursa 组件，
/// 并对迁移窗口与 Ursa MessageBox 做额外抓取；产物与日志写入 artifacts/ui-eval。
/// </summary>
internal static class SelfCheckRunner
{
    private const int PageWidth = 1280;
    private const int PageHeight = 800;

    public static async Task<SelfCheckReport> RunAsync(IClassicDesktopStyleApplicationLifetime desktop, bool shutdown)
    {
        var stopwatch = Stopwatch.StartNew();
        var outputDir = EvalPaths.OutputDirectory();
        var log = new StringBuilder();
        int screenshots = 0;
        int failures = 0;

        log.AppendLine($"time={DateTimeOffset.Now:O}");
        log.AppendLine($"output={outputDir}");
        log.AppendLine($"runtime={Environment.Version} os={Environment.OSVersion} x64={Environment.Is64BitProcess}");
        log.AppendLine("tree-datagrid=REPLACED (Semi/Ursa 不提供 TreeDataGrid 控件；Avalonia.Controls.TreeDataGrid 12.0.0 需 Avalonia Accelerate 商业许可 AVLIC0001；改用 Avalonia 内置 MIT TreeView)");
        log.AppendLine();

        string logPath = Path.Combine(outputDir, "selfcheck.log");
        void Flush()
        {
            try { File.WriteAllText(logPath, log.ToString()); } catch { /* ignore */ }
        }

        void Record((int Count, bool Failed) result)
        {
            screenshots += result.Count;
            if (result.Failed)
                failures++;
            Flush();
        }

        Flush();

        string? themeFilter = EvalPaths.ArgValue(Program.Args, "--theme");
        var themes = ThemeService.ConcreteOptions
            .Where(t => themeFilter is null || string.Equals(t.Key, themeFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        try
        {
            foreach (var theme in themes)
            {
                ThemeService.Apply(theme);
                await WaitForRenderAsync(250);

                var gridPage = new DataGridPage();
                long before = Environment.WorkingSet;

                Record(await CapturePageAsync(new GalleryPage(), theme, "gallery", outputDir, log));
                Record(await CapturePageAsync(gridPage, theme, "datagrid", outputDir, log,
                    () => $"rows={gridPage.RowCount} realizedRowsInVisualTree={gridPage.GetVisualDescendants().Count(v => v.GetType().Name == "DataGridRow")} workingSetMb={before / 1024 / 1024}"));
                var treePage = new TreeViewPage();
                Record(await CapturePageAsync(treePage, theme, "treeview", outputDir, log,
                    () => $"roots={treePage.NodeCount} realizedTreeViewItems={treePage.GetVisualDescendants().Count(v => v.GetType().Name == "TreeViewItem")}"));
                Record(await CapturePageAsync(new UrsaPage(), theme, "ursa", outputDir, log));
            }

            // 许可说明页只抓一次，作为 TreeDataGrid 不可用的证据。
            if (themeFilter is null)
            {
                ThemeService.Apply(ThemeService.Options[1]);
                await WaitForRenderAsync(200);
                Record(await CapturePageAsync(new TreeDataGridPage(), ThemeService.Options[1], "treedatagrid-license", outputDir, log));
            }

            // 迁移窗口：Light / Dark / 两套代表性高对比
            var windowThemes = themes
                .Where(t => t.Key is "Light" or "Dark" or "Aquatic" or "NightSky")
                .ToArray();

            foreach (var theme in windowThemes)
            {
                ThemeService.Apply(theme);
                await WaitForRenderAsync(220);

                Record(await CaptureWindowAsync(
                    new SettingsWindow(new DefaultAppSettingsService()), theme, "settings", outputDir, log));

                var vm = new QueryHistoryViewModel(new StubQueryHistoryService());
                Record(await CaptureWindowAsync(
                    new QueryHistoryWindow(vm), theme, "query-history", outputDir, log));
            }

            // MessageBox：独立窗口，单独抓取
            foreach (var theme in windowThemes.Where(t => t.Key is "Dark" or "Aquatic"))
            {
                ThemeService.Apply(theme);
                await WaitForRenderAsync(220);
                Record(await CaptureMessageBoxAsync(desktop, theme, outputDir, log));
            }
        }
        catch (Exception ex)
        {
            failures++;
            log.AppendLine($"FATAL {ex}");
        }
        finally
        {
            try
            {
                File.WriteAllText(logPath, log.ToString());
            }
            catch
            {
                // 日志写入失败不影响退出。
            }

            if (shutdown)
            {
                Environment.ExitCode = failures == 0 ? 0 : 1;
                try { desktop.Shutdown(Environment.ExitCode); } catch { /* ignore */ }
            }
        }

        return new SelfCheckReport(screenshots, failures, stopwatch.Elapsed, Path.Combine(outputDir, "selfcheck.log"));
    }

    private static async Task<(int Count, bool Failed)> CapturePageAsync(
        Control page,
        ThemeOption theme,
        string sample,
        string outputDir,
        StringBuilder log,
        Func<string>? extra = null)
    {
        var host = new Window
        {
            Width = PageWidth,
            Height = PageHeight,
            Content = page,
            WindowDecorations = global::Avalonia.Controls.WindowDecorations.None,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(-20000, -20000),
        };

        var stopwatch = Stopwatch.StartNew();
        try
        {
            host.Show();
            await WaitForRenderAsync(200);

            string file = Path.Combine(outputDir, $"{theme.Key.ToLowerInvariant()}-{sample}.png");
            Save(host, file, PageWidth, PageHeight);
            log.AppendLine($"PASS theme={theme.Key} sample={sample} file={Path.GetFileName(file)} ms={stopwatch.ElapsedMilliseconds} {extra?.Invoke()}");
            return (1, false);
        }
        catch (Exception ex)
        {
            log.AppendLine($"FAIL theme={theme.Key} sample={sample} ms={stopwatch.ElapsedMilliseconds} {ex.GetType().Name}: {ex.Message}");
            return (0, true);
        }
        finally
        {
            host.Close();
            await Task.Delay(30);
        }
    }

    private static async Task<(int Count, bool Failed)> CaptureWindowAsync(
        Window window,
        ThemeOption theme,
        string sample,
        string outputDir,
        StringBuilder log)
    {
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new PixelPoint(-20000, -20000);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            window.Show();
            await WaitForRenderAsync(250);

            int width = (int)(window.Bounds.Width > 0 ? window.Bounds.Width : window.Width);
            int height = (int)(window.Bounds.Height > 0 ? window.Bounds.Height : window.Height);
            string file = Path.Combine(outputDir, $"{theme.Key.ToLowerInvariant()}-{sample}.png");
            Save(window, file, width, height);
            log.AppendLine($"PASS theme={theme.Key} sample={sample} file={Path.GetFileName(file)} ms={stopwatch.ElapsedMilliseconds}");
            return (1, false);
        }
        catch (Exception ex)
        {
            log.AppendLine($"FAIL theme={theme.Key} sample={sample} ms={stopwatch.ElapsedMilliseconds} {ex.GetType().Name}: {ex.Message}");
            return (0, true);
        }
        finally
        {
            window.Close();
            await Task.Delay(30);
        }
    }

    private static async Task<(int Count, bool Failed)> CaptureMessageBoxAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        ThemeOption theme,
        string outputDir,
        StringBuilder log)
    {
        var page = new UrsaPage();
        var host = new Window
        {
            Width = 900,
            Height = 600,
            Content = page,
            WindowDecorations = global::Avalonia.Controls.WindowDecorations.None,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(-20000, -20000),
        };

        var stopwatch = Stopwatch.StartNew();
        try
        {
            host.Show();
            await WaitForRenderAsync(250);

            var messageTask = page.ShowDemoMessageAsync();
            await Task.Delay(900);

            var dialog = desktop.Windows.FirstOrDefault(w => !ReferenceEquals(w, host)
                                                             && w.GetType().Name.Contains("MessageBox", StringComparison.Ordinal));
            if (dialog is null)
            {
                log.AppendLine($"FAIL theme={theme.Key} sample=messagebox reason=dialog-not-found");
                return (0, true);
            }

            int width = (int)dialog.Bounds.Width;
            int height = (int)dialog.Bounds.Height;
            string file = Path.Combine(outputDir, $"{theme.Key.ToLowerInvariant()}-messagebox.png");
            Save(dialog, file, width, height);
            log.AppendLine($"PASS theme={theme.Key} sample=messagebox file={Path.GetFileName(file)} size={width}x{height} ms={stopwatch.ElapsedMilliseconds}");

            dialog.Close();
            await Task.WhenAny(messageTask, Task.Delay(2000));
            return (1, false);
        }
        catch (Exception ex)
        {
            log.AppendLine($"FAIL theme={theme.Key} sample=messagebox ms={stopwatch.ElapsedMilliseconds} {ex.GetType().Name}: {ex.Message}");
            return (0, true);
        }
        finally
        {
            host.Close();
            await Task.Delay(50);
        }
    }

    private static void Save(Visual visual, string file, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(visual);
        bitmap.Save(file);
    }

    private static async Task WaitForRenderAsync(int millis)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(millis);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}

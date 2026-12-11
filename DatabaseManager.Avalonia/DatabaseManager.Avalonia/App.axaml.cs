using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using DatabaseManager.AppCore;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Views;
using DatabaseManager.Profile.Manager;
using Microsoft.Extensions.DependencyInjection;

namespace DatabaseManager.Avalonia;

public partial class App : Application
{
    private IServiceProvider? _services;

    /// <summary>全局 DI 服务容器（供主窗口打开子窗口时解析依赖）。</summary>
    public IServiceProvider? Services => _services;

    public override void Initialize()
    {
        System.Diagnostics.Trace.WriteLine("startup|app-xaml-start");
        AvaloniaXamlLoader.Load(this);
        System.Diagnostics.Trace.WriteLine("startup|app-xaml-end");

        System.Diagnostics.Trace.WriteLine("startup|app-initialize-end");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Start on the running UI dispatcher; an async profile load can outlast
            // Avalonia's initial attempt to show MainWindow.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Dispatcher.UIThread.Post(() => _ = InitializeDesktopAsync(desktop));
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeDesktopAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            // 注册代码页编码提供程序（GBK/GB18030 等在 .NET Core 后需显式注册）。
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            // 配置文件必须在构建服务和窗口前完成初始化；await 避免在 UI 线程同步阻塞异步迁移逻辑。
            System.Diagnostics.Trace.WriteLine("startup|profile-start");
            await ProfileBaseManager.InitAsync();
            System.Diagnostics.Trace.WriteLine("startup|profile-end");

            _services = new ServiceCollection()
                .AddAppCore()
                .BuildServiceProvider();
            System.Diagnostics.Trace.WriteLine("startup|container-end");

            // The fixture suites need a real owner for menus and modal dialogs.
            desktop.MainWindow = Program.SmokeArgs.Any(a => a is "--p0" or "--p2") ? new Window() : new MainWindow
            {
                DataContext = _services.GetRequiredService<MainWindowViewModel>(),
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://DatabaseManager/Assets/database-manager.ico"))),
            };
            desktop.MainWindow.Show();
            System.Diagnostics.Trace.WriteLine("startup|main-window-ready");
        }
        catch (Exception ex)
        {
            AppExceptionHandler.Report(ex, "应用初始化", showDialog: false);
            if (Program.SmokeRequested)
            {
                FailSmoke(desktop, ex);
                return;
            }

            desktop.MainWindow = CreateStartupErrorWindow(ex);
            desktop.MainWindow.Show();
        }

        if (!Program.SmokeRequested)
        {
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
        }

        // 冒烟测试模式：主窗口就绪后异步驱动全界面拍屏；完成后自动 Shutdown。
        if (Program.SmokeRequested)
        {
            try
            {
                if (Program.SmokeArgs.Contains("--p0")) await DatabaseManager.Avalonia.Smoke.P0SmokeHarness.RunAsync();
                else if (Program.SmokeArgs.Contains("--p2")) await DatabaseManager.Avalonia.Smoke.P2SmokeHarness.RunAsync();
                else await DatabaseManager.Avalonia.Smoke.SmokeHarness.RunAsync(Program.SmokeArgs);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                LogSmokeFailure(ex);
            }
            finally
            {
                // --pause：保留窗口供真实鼠标点击验证（配合 --smoke --p0），窗口关闭后应用自然退出。
                bool pause = Program.SmokeArgs.Contains("--pause");
                if (pause && Program.SmokeArgs.Any(a => a is "--p0" or "--p2"))
                {
                    desktop.MainWindow?.Close();
                }

                if (Environment.ExitCode != 0 || !pause || !desktop.Windows.Any(w => w.IsVisible))
                {
                    desktop.Shutdown(Environment.ExitCode);
                }
                else
                {
                    desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
                }
            }
        }
    }

    private static void FailSmoke(IClassicDesktopStyleApplicationLifetime desktop, Exception exception)
    {
        Environment.ExitCode = 1;
        LogSmokeFailure(exception);
        // 初始化可能在 Avalonia 进入桌面事件循环前失败。
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown(Environment.ExitCode));
    }

    private static void LogSmokeFailure(Exception exception)
    {
        try { System.IO.File.AppendAllText(DatabaseManager.Avalonia.Smoke.SmokeHarness.LogFile, $"[smoke] 失败：{exception}\n"); } catch { }
    }

    private static global::Avalonia.Controls.Window CreateStartupErrorWindow(Exception exception)
    {
        var window = new global::Avalonia.Controls.Window
        {
            Title = "DatabaseManager - 启动失败",
            Width = 620,
            Height = 300,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        var closeButton = new global::Avalonia.Controls.Button
        {
            Content = "关闭",
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Right,
            MinWidth = 90,
        };
        closeButton.Click += (_, _) => window.Close();
        window.Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 16,
            Children =
            {
                new global::Avalonia.Controls.TextBlock
                {
                    Text = "应用初始化失败",
                    FontSize = 22,
                    FontWeight = global::Avalonia.Media.FontWeight.SemiBold,
                },
                new global::Avalonia.Controls.TextBlock
                {
                    Text = AppExceptionHandler.BuildUserMessage(exception, "应用初始化"),
                    TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                },
                closeButton,
            },
        };
        return window;
    }
}

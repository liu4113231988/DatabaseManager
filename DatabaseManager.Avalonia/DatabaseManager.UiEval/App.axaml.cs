using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace DatabaseManager.UiEval;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            window.Opened += OnMainWindowOpened;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnMainWindowOpened(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        if (Program.AotSmokeRequested)
        {
            DispatcherTimer.RunOnce(
                () => AotSmoke.Complete(desktop),
                TimeSpan.FromSeconds(1.8));
            return;
        }

        if (Program.SelfCheckRequested)
        {
            _ = SelfCheckRunner.RunAsync(desktop, shutdown: true);
        }
    }
}

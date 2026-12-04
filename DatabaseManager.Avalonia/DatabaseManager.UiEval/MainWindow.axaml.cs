using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;

namespace DatabaseManager.UiEval;

public partial class MainWindow : Window
{
    private bool _initialized;

    public MainWindow()
    {
        InitializeComponent();

        foreach (var option in ThemeService.Options)
            CmbTheme.Items.Add(new ComboBoxItem { Content = option.DisplayName, Tag = option });

        CmbTheme.SelectedIndex = 1; // Light
        _initialized = true;
        ApplySelectedTheme();
    }

    private ThemeOption? SelectedOption => (CmbTheme.SelectedItem as ComboBoxItem)?.Tag as ThemeOption;

    private void CmbTheme_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initialized)
            ApplySelectedTheme();
    }

    private void ApplySelectedTheme()
    {
        var option = SelectedOption;
        if (option is null)
            return;

        ThemeService.Apply(option);
        TxtTheme.Text = $"当前：{ThemeService.Resolve(option).Key}";
    }

    private async void BtnSelfCheck_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        BtnSelfCheck.IsEnabled = false;
        TxtTheme.Text = "自检运行中…";
        try
        {
            var report = await SelfCheckRunner.RunAsync(desktop, shutdown: false);
            TxtTheme.Text = $"自检完成：{report.ScreenshotCount} 张截图，耗时 {report.Elapsed.TotalSeconds:0.0}s";
        }
        catch (System.Exception ex)
        {
            TxtTheme.Text = "自检失败：" + ex.Message;
        }
        finally
        {
            BtnSelfCheck.IsEnabled = true;
            ApplySelectedTheme();
        }
    }
}

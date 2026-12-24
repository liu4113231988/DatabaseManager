using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Ursa.Controls;

namespace DatabaseManager.Avalonia.Views;

/// <summary>Structured application information, with scrolling only when the available height requires it.</summary>
public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var version = typeof(Program).Assembly.GetName().Version;
        VersionText.Text = version is null ? "版本未知" : $"v{version.Major}.{version.Minor}.{version.Build}";
    }

    private async void CopyRepository_Click(object? sender, RoutedEventArgs e)
    {
        try { if (Clipboard is { } clipboard) await clipboard.SetTextAsync(RepositoryText.Text ?? string.Empty); }
        catch (Exception) { await MessageBox.ShowAsync(this, "无法复制仓库地址，请直接选中文本复制。", "复制失败", MessageBoxIcon.Warning, MessageBoxButton.OK); }
    }

    private async void OpenRepository_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Uri.TryCreate(RepositoryText.Text, UriKind.Absolute, out var uri) && await Launcher.LaunchUriAsync(uri)) return;
        }
        catch (Exception) { /* The visible URL remains available for copying. */ }
        await MessageBox.ShowAsync(this, "无法打开浏览器，请复制仓库地址后手动访问。", "打开仓库", MessageBoxIcon.Warning, MessageBoxButton.OK);
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}

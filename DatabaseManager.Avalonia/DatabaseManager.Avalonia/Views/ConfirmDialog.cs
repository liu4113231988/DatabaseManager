using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 中文确认对话框，替代 MsBox 的 Yes/No（其按钮文案为英文且无法本地化）。
/// 返回值：true = 是，false = 否，null = 取消（仅三按钮时可能返回）。
/// </summary>
public static class ConfirmDialog
{
    public static async Task<bool> ShowAsync(Window owner, string title, string message)
        => await ShowCoreAsync(owner, title, message, allowCancel: false) == true;

    public static async Task<bool?> ShowWithCancelAsync(Window owner, string title, string message)
        => await ShowCoreAsync(owner, title, message, allowCancel: true);

    private static async Task<bool?> ShowCoreAsync(Window owner, string title, string message, bool allowCancel)
    {
        var window = new Window
        {
            Title = title,
            Icon = owner.Icon,
            ShowInTaskbar = false,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16), Spacing = 14 };
        panel.Children.Add(new ScrollViewer
        {
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 12 },
            MaxHeight = 360,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        });

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };

        bool? result = null;

        var yesButton = new Button { Content = "是", MinWidth = 80, Padding = new Thickness(14, 6), IsDefault = true };
        yesButton.Click += (_, _) => { result = true; window.Close(); };

        var noButton = new Button { Content = "否", MinWidth = 80, Padding = new Thickness(14, 6) };
        noButton.Click += (_, _) => { result = false; window.Close(); };
        // 两按钮时 Esc 等同「否」；三按钮时 Esc 交给「取消」。
        if (!allowCancel) noButton.IsCancel = true;

        buttonPanel.Children.Add(yesButton);
        buttonPanel.Children.Add(noButton);

        if (allowCancel)
        {
            var cancelButton = new Button { Content = "取消", MinWidth = 80, Padding = new Thickness(14, 6), IsCancel = true };
            cancelButton.Click += (_, _) => { result = null; window.Close(); };
            buttonPanel.Children.Add(cancelButton);
        }

        panel.Children.Add(buttonPanel);
        window.Content = panel;

        await window.ShowDialog(owner);
        return result;
    }
}

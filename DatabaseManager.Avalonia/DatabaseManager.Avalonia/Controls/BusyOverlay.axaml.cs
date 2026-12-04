using Avalonia;
using Avalonia.Controls;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>
/// 通用忙碌提示。IsHitTestVisible=false，只做视觉反馈，不阻塞原有输入。
/// </summary>
public partial class BusyOverlay : UserControl
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<BusyOverlay, bool>(nameof(IsActive));

    public static readonly StyledProperty<string> MessageProperty =
        AvaloniaProperty.Register<BusyOverlay, string>(nameof(Message), string.Empty);

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public string Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public BusyOverlay()
    {
        InitializeComponent();
    }
}

using Avalonia;
using Avalonia.Controls;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>
/// 通用空状态提示。宿主通过 IsVisible 控制显隐，控件本身不拦截输入。
/// </summary>
public partial class EmptyState : UserControl
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<EmptyState, string>(nameof(Title), string.Empty);

    public static readonly StyledProperty<string> DescriptionProperty =
        AvaloniaProperty.Register<EmptyState, string>(nameof(Description), string.Empty);

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public EmptyState()
    {
        InitializeComponent();
    }
}

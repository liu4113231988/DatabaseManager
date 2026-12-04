using Avalonia;
using Avalonia.Controls;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>
/// 对话框通用外壳，统一标题区、内容区、页脚与状态条布局。
/// </summary>
public partial class DialogFrame : UserControl
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<DialogFrame, string>(nameof(Title), string.Empty);

    public static readonly StyledProperty<string> SubtitleProperty =
        AvaloniaProperty.Register<DialogFrame, string>(nameof(Subtitle), string.Empty);

    public static readonly StyledProperty<string> StatusMessageProperty =
        AvaloniaProperty.Register<DialogFrame, string>(nameof(StatusMessage), string.Empty);

    public static readonly StyledProperty<object?> BodyProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(Body));

    public static readonly StyledProperty<object?> FooterProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(Footer));

    public static readonly StyledProperty<object?> StatusContentProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(StatusContent));

    public static readonly StyledProperty<object?> HeaderContentProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(HeaderContent));

    public static readonly StyledProperty<object?> SubtitleContentProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(SubtitleContent));

    public static readonly StyledProperty<object?> ToolbarProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(Toolbar));

    public static readonly StyledProperty<object?> FooterLeadingProperty =
        AvaloniaProperty.Register<DialogFrame, object?>(nameof(FooterLeading));

    public static readonly StyledProperty<bool> ShowStatusBarProperty =
        AvaloniaProperty.Register<DialogFrame, bool>(nameof(ShowStatusBar), true);

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string StatusMessage
    {
        get => GetValue(StatusMessageProperty);
        set => SetValue(StatusMessageProperty, value);
    }

    public object? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    public object? StatusContent
    {
        get => GetValue(StatusContentProperty);
        set => SetValue(StatusContentProperty, value);
    }

    public object? HeaderContent
    {
        get => GetValue(HeaderContentProperty);
        set => SetValue(HeaderContentProperty, value);
    }

    public object? SubtitleContent
    {
        get => GetValue(SubtitleContentProperty);
        set => SetValue(SubtitleContentProperty, value);
    }

    public object? Toolbar
    {
        get => GetValue(ToolbarProperty);
        set => SetValue(ToolbarProperty, value);
    }

    public object? FooterLeading
    {
        get => GetValue(FooterLeadingProperty);
        set => SetValue(FooterLeadingProperty, value);
    }

    public bool ShowStatusBar
    {
        get => GetValue(ShowStatusBarProperty);
        set => SetValue(ShowStatusBarProperty, value);
    }

    public DialogFrame()
    {
        InitializeComponent();
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>Selectable, scrollable information panel; never exposes an edit control or insertion caret.</summary>
public partial class ReadOnlyTextView : UserControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ReadOnlyTextView, string?>(nameof(Text), string.Empty);
    public static readonly StyledProperty<string> PlaceholderTextProperty =
        AvaloniaProperty.Register<ReadOnlyTextView, string>(nameof(PlaceholderText), "暂无内容");
    public static readonly StyledProperty<TextWrapping> TextWrappingProperty =
        AvaloniaProperty.Register<ReadOnlyTextView, TextWrapping>(nameof(TextWrapping), TextWrapping.Wrap);
    public static readonly StyledProperty<ScrollBarVisibility> HorizontalScrollBarVisibilityProperty =
        AvaloniaProperty.Register<ReadOnlyTextView, ScrollBarVisibility>(nameof(HorizontalScrollBarVisibility), ScrollBarVisibility.Disabled);

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string PlaceholderText { get => GetValue(PlaceholderTextProperty); set => SetValue(PlaceholderTextProperty, value); }
    public TextWrapping TextWrapping { get => GetValue(TextWrappingProperty); set => SetValue(TextWrappingProperty, value); }
    public ScrollBarVisibility HorizontalScrollBarVisibility { get => GetValue(HorizontalScrollBarVisibilityProperty); set => SetValue(HorizontalScrollBarVisibilityProperty, value); }

    public ReadOnlyTextView() => InitializeComponent();

    public void ResetView()
    {
        TextDisplay.ClearSelection();
        TextScroll.Offset = default;
    }
}

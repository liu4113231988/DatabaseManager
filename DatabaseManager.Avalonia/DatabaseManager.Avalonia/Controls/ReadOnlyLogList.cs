using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>Virtualized operation log with user-initiated copy; does not join the collection on each new line.</summary>
public sealed class ReadOnlyLogList : ListBox
{
    protected override Type StyleKeyOverride => typeof(ListBox);

    public ReadOnlyLogList()
    {
        SelectionMode = SelectionMode.Multiple;
        var copy = new MenuItem { Header = "复制选中日志" };
        var copyAll = new MenuItem { Header = "复制全部日志" };
        copy.Click += async (_, _) => await CopyAsync(false);
        copyAll.Click += async (_, _) => await CopyAsync(true);
        ContextMenu = new ContextMenu { ItemsSource = new[] { copy, copyAll } };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.C && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
        {
            e.Handled = true;
            _ = CopyAsync(false);
            return;
        }
        base.OnKeyDown(e);
    }

    public async Task CopyAsync(bool all)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var lines = all ? Items.OfType<string>() : Selection.SelectedIndexes.Order().Select(i => Items[i]).OfType<string>();
        string text = string.Join(Environment.NewLine, lines);
        if (text.Length == 0) return;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception) { /* Clipboard may be locked by another process. Logs remain available. */ }
    }
}

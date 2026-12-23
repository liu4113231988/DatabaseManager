using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia;
using Avalonia.Media;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>为停靠及浮动查询结果构建不依赖反射的显示和编辑模板。</summary>
public static class ResultGridHelper
{
    // 按 DataGrid 实例缓存列签名与所属标签，避免重复执行相同查询或状态变化时重建列。
    private static readonly ConditionalWeakTable<DataGrid, ColumnBinding> _bindings = new();

    public static void RebuildColumns(DataGrid grid, QueryTabViewModel tabVm)
    {
        string signature = BuildColumnSignature(tabVm);
        if (_bindings.TryGetValue(grid, out var binding)
            && ReferenceEquals(binding.Tab, tabVm)
            && string.Equals(binding.Signature, signature, StringComparison.Ordinal))
        {
            return;
        }

        _bindings.Remove(grid);
        _bindings.Add(grid, new ColumnBinding(tabVm, signature));

        grid.KeyDown -= OnKeyDown;
        grid.KeyDown += OnKeyDown;
        grid.BeginningEdit -= OnBeginningEdit;
        grid.BeginningEdit += OnBeginningEdit;
        grid.CellEditEnding -= OnCellEditEnding;
        grid.CellEditEnding += OnCellEditEnding;
        grid.Columns.Clear();

        for (int i = 0; i < tabVm.Columns.Count; i++)
        {
            int column = i;
            bool editableColumn = tabVm.IsColumnEditable(i);
            bool isPrimaryKey = tabVm.IsPrimaryKeyColumn(i);
            string header = isPrimaryKey ? $"🔑 {tabVm.Columns[i]}" : tabVm.Columns[i];

            grid.Columns.Add(new DataGridTemplateColumn
            {
                Header = header,
                IsReadOnly = !editableColumn,
                CanUserResize = true,
                // Let the actual header (including theme padding and sort glyph) participate in
                // the virtualized grid's normal measurement, even when there are no data cells.
                HeaderTemplate = HeaderTemplate,
                Width = DataGridLength.Auto,
                MinWidth = 64,
                CellTemplate = new FuncDataTemplate<QueryResultRow>((row, _) => CreateDisplay(row, column)),
                CellEditingTemplate = editableColumn
                    ? new FuncDataTemplate<QueryResultRow>((row, _) => CreateEditor(tabVm, row, column))
                    : null,
            });
        }
    }

    private static readonly FuncDataTemplate<string> HeaderTemplate = new((label, _) =>
    {
        var text = new ResultHeaderText { Text = label, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(text, label); // Full alias remains available even after the user narrows the column.
        return text;
    });

    private sealed class ResultHeaderText : TextBlock
    {
        protected override Size MeasureOverride(Size available)
        {
            // Bound only the initial natural width; the user can drag wider, or narrower.
            var measured = base.MeasureOverride(available);
            return new Size(Math.Min(512, measured.Width), measured.Height);
        }
    }

    private static string BuildColumnSignature(QueryTabViewModel tabVm)
    {
        var sb = new System.Text.StringBuilder(tabVm.Columns.Count * 24);
        for (int i = 0; i < tabVm.Columns.Count; i++)
        {
            sb.Append(tabVm.Columns[i]).Append('\u001f')
              .Append(tabVm.IsColumnEditable(i) ? '1' : '0')
              .Append(tabVm.IsPrimaryKeyColumn(i) ? '1' : '0')
              .Append('\u001e');
        }
        return sb.ToString();
    }

    private sealed record ColumnBinding(QueryTabViewModel Tab, string Signature);

    private static void OnBeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        // The DataGrid can try to edit an already-selected cell on a single click.
        // Keep clicks for selection; double-click and keyboard edit still work.
        if (e.EditingEventArgs is PointerPressedEventArgs { ClickCount: < 2 }
            || e.Row.DataContext is not QueryResultRow row || row.State == DataRowState.Deleted)
        {
            e.Cancel = true;
        }
    }

    private static void OnCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Cancel || e.EditAction != DataGridEditAction.Commit || e.Column.IsReadOnly)
            return;

        // Template columns may wrap their editing control in a ContentPresenter.
        var box = e.EditingElement as TextBox
            ?? e.EditingElement.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Tag is CellEdit);
        if (box?.Tag is not CellEdit edit
            || !ReferenceEquals(e.Row.DataContext, edit.Row)
            || edit.Row.State == DataRowState.Deleted)
        {
            return;
        }

        edit.Tab.ApplyCellValue(edit.Row, edit.Column, box.Text ?? string.Empty);
    }

    private static TextBlock CreateDisplay(QueryResultRow? row, int column)
    {
        var text = new PreviewText
        {
            Text = Preview(row?[column]),
            Tag = column,
            FontSize = 14,
            LineHeight = 20,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
        };
        if (row is null) return text;

        string propertyName = $"Item[{column}]";
        void Update(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == propertyName || string.IsNullOrEmpty(e.PropertyName))
                text.Text = Preview(row[column]);
        }
        text.AttachedToVisualTree += (_, _) => row.PropertyChanged += Update;
        text.DetachedFromVisualTree += (_, _) => row.PropertyChanged -= Update;
        return text;
    }

    private static TextBox CreateEditor(QueryTabViewModel tab, QueryResultRow? row, int column) => new()
    {
        Text = row?[column] ?? string.Empty,
        Tag = row is null ? null : new CellEdit(tab, row, column),
        VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch,
        HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
        // Keep the input within the grid row instead of applying the global 26px minimum.
        MinHeight = 0,
        FontSize = 14,
        Padding = new global::Avalonia.Thickness(8, 0),
        VerticalContentAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
    };

    // Bound automatic measurement, not the user's width: resized cells can still use all available space.
    private sealed class PreviewText : TextBlock
    {
        protected override Size MeasureOverride(Size availableSize)
            => base.MeasureOverride(new Size(Math.Min(availableSize.Width, 460), availableSize.Height));
    }

    internal static string? Preview(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        int length = Math.Min(value.Length, 128);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1])) length--;
        ReadOnlySpan<char> prefix = value.AsSpan(0, length);
        int end = prefix.IndexOfAny("\r\n\v\f\u0085\u2028\u2029");
        bool hasTab = prefix.Contains('\t');
        if (end < 0 && !hasTab && length == value.Length) return value;
        var line = value[..(end < 0 ? length : end)];
        if (hasTab) line = line.Replace('\t', ' ');
        return end >= 0 ? line + " ↵ …" : length < value.Length ? line + "…" : line;
    }

    public static void AddCellActions(ContextMenu menu, DataGrid grid, QueryTabViewModel tab, ContextRequestedEventArgs e)
    {
        var row = grid.SelectedItem as QueryResultRow;
        int col = grid.CurrentColumn is { } current ? grid.Columns.IndexOf(current) : -1;
        if (e.TryGetPosition(grid, out var pt))
        {
            // Mouse context uses the actual pointed cell even if a different column was previously active.
            var cell = (grid.InputHitTest(pt) as Visual)?.GetSelfAndVisualAncestors().OfType<DataGridCell>().FirstOrDefault();
            row = cell?.DataContext as QueryResultRow;
            col = cell?.GetVisualDescendants().OfType<PreviewText>().FirstOrDefault()?.Tag as int?
                ?? cell?.GetVisualDescendants().OfType<TextBox>().Select(t => t.Tag).OfType<CellEdit>().FirstOrDefault()?.Column ?? -1;
        }
        bool valid = row != null && col >= 0 && col < tab.Columns.Count;
        var raw = valid ? row![col] ?? string.Empty : string.Empty;
        var title = valid ? tab.Columns[col] : string.Empty;
        var show = new MenuItem { Header = "查看完整内容 (F4)", IsEnabled = valid };
        show.Click += async (_, _) => await ShowValueAsync(grid, title, raw);
        var copy = new MenuItem { Header = "复制单元格", IsEnabled = valid };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(grid)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(raw);
                tab.StatusMessage = $"已复制单元格 [{title}] 的值。";
            }
        };
        menu.Items.Add(show);
        menu.Items.Add(copy);
    }

    private static async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F4 || e.KeyModifiers != KeyModifiers.None || sender is not DataGrid grid ||
            grid.SelectedItem is not QueryResultRow row || grid.CurrentColumn == null || !_bindings.TryGetValue(grid, out var binding)) return;
        int column = grid.Columns.IndexOf(grid.CurrentColumn);
        if (column < 0 || column >= binding.Tab.Columns.Count) return;
        e.Handled = true;
        await ShowValueAsync(grid, binding.Tab.Columns[column], row[column] ?? string.Empty);
    }

    private static async Task ShowValueAsync(DataGrid grid, string column, string raw)
    {
        if (TopLevel.GetTopLevel(grid) is not Window owner) return;
        var content = new TextBox { Text = raw, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontSize = 14, Margin = new Thickness(12) };
        var window = new Window { Title = $"单元格内容 · {column}", Width = 700, Height = 440,
            Icon = owner.Icon, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content };
        window.Opened += (_, _) => content.Focus();
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        await window.ShowDialog(owner);
    }

    private sealed record CellEdit(QueryTabViewModel Tab, QueryResultRow Row, int Column);
}

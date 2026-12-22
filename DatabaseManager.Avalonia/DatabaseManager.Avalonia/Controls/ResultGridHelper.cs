using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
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
                // Auto 会遍历全部数据行测量单元格宽度；大结果集下代价极高。
                // SizeToCells 只测量已实现的可见单元格，保留自适应与手动调宽能力。
                Width = DataGridLength.SizeToCells,
                MinWidth = 40,
                CellTemplate = new FuncDataTemplate<QueryResultRow>((row, _) => CreateDisplay(row, column)),
                CellEditingTemplate = editableColumn
                    ? new FuncDataTemplate<QueryResultRow>((row, _) => CreateEditor(tabVm, row, column))
                    : null,
            });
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
        var text = new TextBlock
        {
            Text = row?[column],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
        };
        if (row is null) return text;

        string propertyName = $"Item[{column}]";
        void Update(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == propertyName || string.IsNullOrEmpty(e.PropertyName))
                text.Text = row[column];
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
        Padding = new global::Avalonia.Thickness(4, 0),
        VerticalContentAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
    };

    private sealed record CellEdit(QueryTabViewModel Tab, QueryResultRow Row, int Column);
}

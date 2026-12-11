using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>为停靠及浮动查询结果构建不依赖反射的显示和编辑模板。</summary>
public static class ResultGridHelper
{
    public static void RebuildColumns(DataGrid grid, QueryTabViewModel tabVm)
    {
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
                Width = DataGridLength.Auto,
                MinWidth = 40,
                CellTemplate = new FuncDataTemplate<QueryResultRow>((row, _) => CreateDisplay(row, column)),
                CellEditingTemplate = editableColumn
                    ? new FuncDataTemplate<QueryResultRow>((row, _) => CreateEditor(tabVm, row, column))
                    : null,
            });
        }
    }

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
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
        };
        if (row is null) return text;

        string propertyName = $"Item[{column}]";
        void Update(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == propertyName || string.IsNullOrEmpty(e.PropertyName))
                text.Text = row[column];
        }
        text.AttachedToVisualTree += (_, _) =>
        {
            text.Text = row[column];
            row.PropertyChanged += Update;
        };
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

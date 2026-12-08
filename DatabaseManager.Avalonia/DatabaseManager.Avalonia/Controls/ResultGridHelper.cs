using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Controls;

/// <summary>
/// 查询结果网格的共享助手：按查询标签列集合重建数据列（主窗口与浮动结果窗口共用）。
/// 使用 FuncDataTemplate 直接读写 QueryResultRow，避免 AOT 下 Binding(string) 的反射路径。
/// </summary>
public static class ResultGridHelper
{
    /// <summary>按查询标签的列集合重建指定结果网格的数据列。</summary>
    public static void RebuildColumns(DataGrid grid, QueryTabViewModel tabVm)
    {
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
                CellTemplate = editableColumn
                    ? new FuncDataTemplate<QueryResultRow>((row, _) => CreateEditor(row, column))
                    : new FuncDataTemplate<QueryResultRow>((row, _) => new TextBlock
                    {
                        Text = row?[column],
                        // 单元格里只占文本高度并垂直居中，避免 Stretch 时文字贴在行上沿。
                        VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
                    }),
            });
        }
    }

    private static TextBox CreateEditor(QueryResultRow? row, int column)
    {
        var box = new TextBox
        {
            Text = row?[column] ?? string.Empty,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Stretch,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            // 全局 TextBox 样式按 26px 高设计，放进 24px 行会被裁切；这里收回到行内并垂直居中。
            MinHeight = 0,
            Padding = new global::Avalonia.Thickness(4, 0),
            VerticalContentAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
        };

        void Commit()
        {
            if (row is null) return;
            string value = box.Text ?? string.Empty;
            if (!string.Equals(row[column], value, StringComparison.Ordinal))
            {
                row.SetValue(column, value);
            }
        }

        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == global::Avalonia.Input.Key.Enter)
            {
                Commit();
            }
        };
        return box;
    }
}

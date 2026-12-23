using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Controls;
using DatabaseManager.Avalonia.Views;

namespace DatabaseManager.Avalonia.Smoke;

public static class ResultReadabilityChecks
{
    // Shared by the desktop smoke suite and the isolated headless geometry probe.
    public static async Task RunAsync(ConnectionItem item, IDbConnectionService connections, IQueryService query, string output)
    {
        string raw = "第一行：检查采样点\r\n第二行：核对数值\t并记录。";
        var schema = new DefaultDbSchemaService(connections);
        var vm = new MainWindowViewModel(schema, connections, query, new DefaultDataEditService(connections),
            new ObjectsExplorerViewModel(schema), new QueryEditorViewModel(query));
        await vm.InitializeAsync();
        var shell = new MainWindow { DataContext = vm };
        var body = shell.Content;
        shell.Content = null;
        var dock = new Window { Content = body, DataContext = vm, Width = 1200, Height = 900 };
        var tab = vm.OpenSqlInNewTab(item.Name, "WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<180) SELECT i AS id, '第一行：检查采样点'||char(13,10)||'第二行：核对数值'||char(9)||'并记录。' AS 说明 FROM n", item.Database)!;
        await tab.ExecuteAsync();
        if (tab.Rows.Count < 2 || tab.Rows[0][1] != raw) throw new InvalidOperationException("Missing multiline result fixture: " + tab.StatusMessage);
        var floating = new FloatingResultWindow(tab, () => { });
        try
        {
            dock.Show();
            floating.Show();
            foreach (var (window, name) in new[] { (dock, "QueryResultGrid"), ((Window)floating, "FloatingGrid") })
            {
                DataGrid? grid = null;
                for (int i = 0; i < 40 && grid == null; i++)
                {
                    await Task.Delay(30);
                    grid = window.GetVisualDescendants().OfType<DataGrid>().FirstOrDefault(g => g.Name == name);
                }
                if (grid == null) throw new InvalidOperationException("Missing grid: " + name);
                ResultGridHelper.RebuildColumns(grid, tab);
                await Task.Delay(150);
                var rows = grid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsEffectivelyVisible).OrderBy(r => r.Index).ToArray();
                if (rows.Length < 2 || rows.Length >= tab.Rows.Count || grid.ColumnHeaderHeight != 36)
                    throw new InvalidOperationException($"Expected virtualized, fixed-height rows in {name} ({rows.Length}/{tab.Rows.Count}).");
                double previousBottom = -1;
                foreach (var row in rows.Take(2))
                {
                    var text = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "第一行：检查采样点 ↵ …");
                    double top = text.TranslatePoint(default, row)!.Value.Y;
                    double y = text.TranslatePoint(default, grid)!.Value.Y;
                    if ((grid.RowHeight != 34 || row.Bounds.Height is < 34 or > 35) || text.FontSize != 14 || text.MaxLines != 1 || text.Bounds.Height > 21 ||
                        top < 4 || top + text.Bounds.Height > row.Bounds.Height - 4 || (previousBottom >= 0 && y - previousBottom < 8))
                        throw new InvalidOperationException($"Crowded geometry: {name}, row {row.Bounds.Height}, text {text.Bounds.Height}, top {top}.");
                    if (previousBottom >= 0) Console.WriteLine($"{name}: row={row.Bounds.Height}, text={text.Bounds.Height}, top={top}, adjacent text gap={y - previousBottom}, realized={rows.Length}/{tab.Rows.Count}.");
                    previousBottom = y + text.Bounds.Height;
                }
                if (grid.GetVisualDescendants().OfType<DataGridCell>().SelectMany(c => c.GetVisualDescendants()).OfType<TextBox>().Any())
                    throw new InvalidOperationException("Viewing rows must not construct editors.");
                grid.SelectedItem = tab.Rows[0];
                grid.CurrentColumn = grid.Columns[1];
                using (var bitmap = new RenderTargetBitmap(new PixelSize((int)grid.Bounds.Width, (int)grid.Bounds.Height)))
                {
                    bitmap.Render(grid);
                    bitmap.Save(Path.Combine(output, name + "-readability.png"), new PngBitmapEncoderOptions());
                }
                var actions = new ContextMenu();
                ResultGridHelper.AddCellActions(actions, grid, tab, new ContextRequestedEventArgs());
                actions.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "复制单元格"))
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Task.Delay(50);
                if (await window.Clipboard!.TryGetTextAsync() != raw)
                    throw new InvalidOperationException("Copy cell must preserve the full original text.");
                grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F4 });
                await Task.Delay(70);
                var viewer = window.OwnedWindows.Single(w => w.Title?.Contains("单元格内容") == true);
                if (viewer.Content is not TextBox { IsReadOnly: true } value || value.Text != raw || tab.Rows[0][1] != raw)
                    throw new InvalidOperationException("The full-value reader must not normalize original line endings or tabs.");
                viewer.Close();
            }
        }
        finally { floating.Close(); dock.Close(); shell.Close(); }
        if (ResultGridHelper.Preview(new string('文', 200000))?.Length != 129 || ResultGridHelper.Preview("甲\t乙") != "甲 乙")
            throw new InvalidOperationException("Long fields must have a bounded preview; tabs must not inflate column measurement.");
    }
}

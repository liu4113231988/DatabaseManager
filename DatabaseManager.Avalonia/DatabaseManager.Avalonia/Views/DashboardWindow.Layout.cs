using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Platform;
using Avalonia.Threading;
using System.Text;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.Avalonia.Controls;
using System.Net;

namespace DatabaseManager.Avalonia.Views;

public partial class DashboardWindow
{
    private void UpdatePages(string? selected = null)
    {
        _updatingPages = true;
        var page = selected ?? PageSelector.SelectedItem?.ToString() ?? "首页";
        var pages = _dashboardService.GetAll().Select(c => c.Page).Append("首页").Distinct().Order().ToArray();
        PageSelector.ItemsSource = pages; PageSelector.SelectedItem = pages.Contains(page) ? page : pages[0]; _updatingPages = false;
    }
    private async void PageChanged(object? sender, SelectionChangedEventArgs e) { if (!_updatingPages && _dashboardService is not null) await RefreshAllAsync(); }
    private async Task<QueryResult> ReadChartAsync(DashboardChart chart, IReadOnlyList<ConnectionItem>? profiles = null)
    {
        var invalid = SqlSafety.ValidateProfilerStatement(chart.Sql); if (invalid is not null) throw new InvalidOperationException("仪表盘只允许单条 SELECT 查询。");
        if (_connections is null) return await _queryService.ExecuteAsync(chart.ConnectionName, chart.Sql, _lifetime.Token, 120);
        profiles ??= await _connections.GetConnectionsAsync(_lifetime.Token);
        var saved = profiles.FirstOrDefault(c => c.Name == chart.ConnectionName) ?? throw new InvalidOperationException("找不到图表连接。");
        var connection = saved.Clone();
        if (!string.IsNullOrWhiteSpace(chart.Database)) connection.Database = chart.Database;
        return await _queryService.ExecuteStandaloneAsync(connection, chart.Sql, _lifetime.Token, 120);
    }
    private void ApplyCardFilter(DashboardCard card)
    {
        if (card.RawResult is null) return;
        try
        {
            var result = DashboardTransform.Apply(card.RawResult, card.Chart.CalculatedFields, FilterColumn.Text, FilterValue.Text);
            card.Update(ChartModelBuilder.Build(card.Chart, result), result.IsTruncated ? "结果已截断，图表基于样本。" : "");
        }
        catch (Exception ex) { card.Update(null, ex.Message); }
    }
    private void ApplyFilter_Click(object? sender, RoutedEventArgs e) { foreach (var card in _cards) ApplyCardFilter(card); }
    private void ClearFilter_Click(object? sender, RoutedEventArgs e) { FilterColumn.Text = ""; FilterValue.Text = ""; ApplyFilter_Click(sender, e); }
    private void CardFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { Tag: DashboardCard card, SelectedItem: string value }) { FilterColumn.Text = card.Chart.XColumn; FilterValue.Text = value; foreach (var target in _cards) ApplyCardFilter(target); }
    }
    private void Presentation_Click(object? sender, RoutedEventArgs e)
    {
        bool presentation = WindowState != WindowState.FullScreen;
        WindowState = presentation ? WindowState.FullScreen : WindowState.Normal; FilterBar.IsVisible = !presentation;
    }
    private async void CardLayout_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: DashboardCard card }) return;
        var copy = card.Chart.Clone();
        var page = new TextBox { Text = copy.Page }; var order = new TextBox { Text = copy.Position.ToString() }; var width = new TextBox { Text = copy.CardWidth.ToString() }; var height = new TextBox { Text = copy.CardHeight.ToString() };
        var calculations = new TextBox { AcceptsReturn = true, Height = 130, Classes = { "multiline" }, Text = string.Join("\n", copy.CalculatedFields.Select(c => c.Name + "=" + c.Expression)) };
        var y = new TextBox { Text = string.Join(",", copy.YColumns) }; var error = new TextBlock { TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
        var save = new Button { Content = "保存布局与计算" };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(18) };
        foreach (var control in new Control[] { new TextBlock { Text = "页名（新名称会建立新页）" }, page, new TextBlock { Text = "页内顺序" }, order, new TextBlock { Text = "卡片宽度 300–1200 / 高度 220–1000" }, width, height, new TextBlock { Text = "计算字段，每行：新列名=[列名]*2；支持四则运算和括号" }, calculations, new TextBlock { Text = "Y 列（逗号分隔，可填写新计算字段）" }, y, error, save }) panel.Children.Add(control);
        var dialog = new Window { Title = "仪表盘布局与计算字段", Width = 550, Height = 650, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { Content = panel } };
        save.Click += (_, _) =>
        {
            try
            {
                copy.Page = page.Text?.Trim() ?? ""; copy.Position = int.Parse(order.Text!); copy.CardWidth = int.Parse(width.Text!); copy.CardHeight = int.Parse(height.Text!);
                copy.CalculatedFields = (calculations.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => { int separator = line.IndexOf('='); if (separator <= 0) throw new ArgumentException("计算字段格式为 名称=表达式。"); return new CalculatedField { Name = line[..separator].Trim(), Expression = line[(separator + 1)..].Trim() }; }).ToList();
                copy.YColumns = (y.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (card.RawResult is not null)
                {
                    var computed = DashboardTransform.Apply(card.RawResult, copy.CalculatedFields);
                    if (copy.YColumns.Any(n => !computed.Columns.Contains(n))) throw new ArgumentException("Y 列不存在。");
                }
                _dashboardService.Save(copy); dialog.Close(true);
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        if (await dialog.ShowDialog<bool>(this)) { UpdatePages(copy.Page); await RefreshAllAsync(); }
    }
    private CancellationTokenSource? _export;
    private bool _choosingOutput;

    private async void ExportPage_Click(object? sender, RoutedEventArgs e)
    {
        if (_export is not null || _choosingOutput) return;
        _choosingOutput = true;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "dashboard.html", ShowOverwritePrompt = true });
            if (file is null || !IsVisible) return;
            var path = file.TryGetLocalPath() ?? throw new IOException("请选择本地输出文件。");
            await ExportPageAsync(path);
            if (IsVisible) DashboardStatus.Text = "已导出当前页图表快照。";
        }
        catch (OperationCanceledException) { if (IsVisible) DashboardStatus.Text = "已取消导出，原文件未更改。"; }
        catch (Exception ex) { if (IsVisible) DashboardStatus.Text = ex.Message; }
        finally { _choosingOutput = false; }
    }

    private void CancelExport_Click(object? sender, RoutedEventArgs e) => _export?.Cancel();

    internal async Task ExportPageAsync(string path)
    {
        if (_export is not null) throw new InvalidOperationException("已有导出正在进行。");
        if (_refreshing || _cards.Any(c => c.Refreshing)) throw new InvalidOperationException("请等待当前页刷新完成后再导出。");
        var page = PageSelector.SelectedItem?.ToString(); var column = FilterColumn.Text; var value = FilterValue.Text;
        var cards = _cards;
        var charts = CardsHost.GetVisualDescendants().OfType<ChartRenderControl>()
            .Select(c => (Control: c, Model: c.Chart, Size: c.Bounds.Size)).ToArray();
        if (charts.Length != cards.Count || charts.Any(c => c.Size.Width < 1 || c.Size.Height < 1))
            throw new InvalidOperationException("当前页图表尚未完成布局，请稍后重试。");
        void CheckPage()
        {
            if (!ReferenceEquals(cards, _cards) || page != PageSelector.SelectedItem?.ToString() ||
                column != FilterColumn.Text || value != FilterValue.Text)
                throw new InvalidOperationException("导出期间页面、图表或筛选发生变化，原文件未更改；请重新导出。");
        }

        static bool Changed((ChartRenderControl Control, ChartRenderModel? Model, Size Size) item) =>
            !ReferenceEquals(item.Model, item.Control.Chart) || item.Size != item.Control.Bounds.Size;
        void RejectChanged() => throw new InvalidOperationException("图表在导出期间发生变化，原文件未更改；请重新导出。");

        using var export = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _export = export; ExportPageButton.IsEnabled = false; CancelExportButton.IsEnabled = true;
        try
        {
            await WorkbenchFileOutput.PublishAsync(path, async (temp, ct) =>
            {
                // Keep at most one chart image in memory. Only Avalonia rendering/pixel capture needs the UI thread.
                using var writer = new StreamWriter(temp, false, new UTF8Encoding(false));
                await writer.WriteAsync("<!doctype html><html lang=\"zh\"><meta charset=\"utf-8\"><title>仪表盘</title><style>body{font-family:sans-serif}main{display:flex;flex-wrap:wrap}figure{border:1px solid #ccc;padding:12px}img{max-width:100%}</style><h1>" +
                    WebUtility.HtmlEncode(page) + "</h1><p>导出时的筛选：" + WebUtility.HtmlEncode(column + " = " + value) + "</p><main>");
                for (int i = 0; i < charts.Length; i++)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    ct.ThrowIfCancellationRequested(); CheckPage();
                    var chart = charts[i];
                    if (Changed(chart)) RejectChanged();
                    DashboardStatus.Text = $"正在导出图表 {i+1}/{charts.Length}…";
                    var size = new PixelSize((int)chart.Size.Width, (int)chart.Size.Height);
                    using var pixels = new WriteableBitmap(size, new Vector(96,96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                    using (var rendered = new RenderTargetBitmap(size, new Vector(96,96)))
                    {
                        rendered.Render(chart.Control);
                        using var locked = pixels.Lock();
                        rendered.CopyPixels(locked);
                    }
                    var title = chart.Model?.Title;
                    await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        using var png = new MemoryStream();
                        pixels.Save(png, new PngBitmapEncoderOptions());
                        ct.ThrowIfCancellationRequested();
                        writer.Write("<figure><figcaption>"); writer.Write(WebUtility.HtmlEncode(title));
                        writer.Write("</figcaption><img alt=\"图表快照\" src=\"data:image/png;base64,");
                        var buffer = png.GetBuffer(); int length = checked((int)png.Length);
                        // Multiples of three allow independent chunks without interior Base64 padding.
                        for (int off = 0; off < length; off += 48 * 1024)
                        {
                            ct.ThrowIfCancellationRequested();
                            writer.Write(Convert.ToBase64String(buffer, off, Math.Min(48 * 1024, length - off)));
                        }
                        writer.Write("\"></figure>");
                    }, ct);
                }
                await writer.WriteAsync("</main></html>");
                await writer.FlushAsync(ct);
                ct.ThrowIfCancellationRequested(); CheckPage();
                if (charts.Any(Changed)) RejectChanged();
            }, export.Token);
        }
        finally { _export = null; ExportPageButton.IsEnabled = true; CancelExportButton.IsEnabled = false; }
    }
}

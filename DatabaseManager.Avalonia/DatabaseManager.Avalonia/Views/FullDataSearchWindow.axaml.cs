using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 全库数据搜索窗口：跨表/视图搜索数据内容，结果可生成 SELECT 在新查询标签打开。
/// </summary>
public partial class FullDataSearchWindow : Window
{
    private readonly IFullDataSearchService _searchService = null!;
    private readonly IDbConnectionService _connectionService = null!;

    /// <summary>打开 SQL 到新查询标签的回调（connectionName, databaseName, sql）。</summary>
    private readonly Action<string, string?, string>? _openSqlCallback;

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _databaseLoadCts;
    private bool _searching;
    private bool _opening;
    private int _revision;
    private SearchContext? _resultContext;
    private SearchContext? _runningContext;

    private sealed record SearchForm(ConnectionItem? Connection, string? Database, string? Schema, string? Keyword,
        bool TextOnly, bool IncludeViews, string? PerTable, string? MaxTables);
    private sealed record SearchContext(ConnectionItem Profile, ConnectionItem Target, string Keyword, int Revision, SearchForm Form);

    private SearchForm CaptureForm()
    {
        var profile = CmbConnection.SelectedItem as ConnectionItem;
        return new SearchForm(profile, profile is null ? null : GetDatabase(profile), TxtSchema.Text, TxtKeyword.Text,
            ChkTextOnly.IsChecked == true, ChkIncludeViews.IsChecked == true, TxtPerTable.Text, TxtMaxTables.Text);
    }

    private void OnFormEdited()
    {
        // Avalonia text/selection notifications can be delivered after clicking Search.
        // Invalidate only a genuinely different input snapshot, not a queued
        // notification for the values the active search already captured.
        var active = _runningContext ?? _resultContext;
        if (active is not null && active.Form == CaptureForm()) return;
        InvalidateResults();
    }

    public FullDataSearchWindow()
    {
        InitializeComponent();
    }

    public FullDataSearchWindow(
        IFullDataSearchService searchService,
        IDbConnectionService connectionService,
        Action<string, string?, string>? openSqlCallback)
        : this()
    {
        _searchService = searchService;
        _connectionService = connectionService;
        _openSqlCallback = openSqlCallback;
        CmbDatabase.PropertyChanged += (_, e) =>
        {
            if (e.Property == ComboBox.TextProperty || e.Property == ComboBox.SelectedItemProperty) OnFormEdited();
        };
        foreach (var input in new[] { TxtSchema, TxtKeyword, TxtPerTable, TxtMaxTables })
            input.TextChanged += (_, _) => OnFormEdited();
        ChkTextOnly.IsCheckedChanged += (_, _) => OnFormEdited();
        ChkIncludeViews.IsCheckedChanged += (_, _) => OnFormEdited();
        ResultsTree.SelectionChanged += (_, _) => UpdateSelection();
    }

    private void InvalidateResults()
    {
        _revision++;
        _cts?.Cancel();
        _resultContext = null;
        ResultsTree.SelectedItem = null;
        ResultsTree.ItemsSource = null;
        TxtProgress.Text = string.Empty;
        TxtSummary.Text = "搜索条件已更改，请重新搜索。";
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        MatchDetails.ResetView();
        MatchDetails.Text = _resultContext is { } context ? ResultsTree.SelectedItem switch
        {
            FullDataSearchTableResult table => $"目标：{context.Target.Name} / {context.Target.Database} / {table.DisplayName}\n关键字：{context.Keyword}\n命中字段：{string.Join("、", table.MatchedColumns.Distinct())}",
            FullDataSearchRow row when FindParentTable(row) is { } parent =>
                $"目标：{context.Target.Name} / {context.Target.Database} / {parent.DisplayName}\n" +
                string.Join(Environment.NewLine, row.Conditions.Select(x => $"{x.Key} = {x.Value}")),
            _ => null
        } : null;
        BtnOpenSelect.IsEnabled = !_searching && !_opening && _resultContext is not null && _openSqlCallback is not null
            && ResultsTree.SelectedItem is FullDataSearchTableResult { MatchedColumns.Count: > 0 } or FullDataSearchRow { Conditions.Count: > 0 };
    }

    private string GetDatabase(ConnectionItem profile) =>
        !string.IsNullOrWhiteSpace(CmbDatabase.Text) ? CmbDatabase.Text.Trim()
        : (CmbDatabase.SelectedItem as string) ?? profile.Database;

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_connectionService is null) return;

        TxtSummary.Text = "正在读取连接...";
        try
        {
            var connections = await _connectionService.GetConnectionsAsync();
            if (!IsVisible) return;

            CmbConnection.ItemsSource = connections;
            TxtSummary.Text = connections.Count == 0 ? "没有已保存的连接。" : string.Empty;
        }
        catch (Exception ex)
        {
            if (IsVisible) TxtSummary.Text = $"读取连接失败：{ex.Message}";
        }
    }

    private async void CmbConnection_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        InvalidateResults();
        _databaseLoadCts?.Cancel();
        CmbDatabase.ItemsSource = null;
        CmbDatabase.SelectedItem = null;
        CmbDatabase.Text = string.Empty;
        if (CmbConnection.SelectedItem is not ConnectionItem connection)
            return;

        // 快速切换连接时取消上一次数据库列表加载，避免晚到的结果覆盖当前选择。
        _databaseLoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _databaseLoadCts = cts;

        // 加载连接下的数据库列表（与连接编辑器同源）。
        CmbDatabase.Text = connection.Database;
        try
        {
            var databases = await _connectionService.TestConnectionAsync(connection, cts.Token);
            if (!IsVisible || cts.IsCancellationRequested || !ReferenceEquals(CmbConnection.SelectedItem, connection))
                return;
            var requested = CmbDatabase.Text;
            CmbDatabase.ItemsSource = databases;
            if (databases.Count > 0)
            {
                var target = databases.FirstOrDefault(d =>
                    string.Equals(d, requested, StringComparison.OrdinalIgnoreCase));
                CmbDatabase.SelectedItem = target;
                CmbDatabase.Text = target ?? requested ?? connection.Database;
            }
        }
        catch (OperationCanceledException)
        {
            // 已被新的选择取代。
        }
        catch
        {
            // 数据库列表加载失败不阻断：用户可手动输入库名。
        }
        finally
        {
            if (ReferenceEquals(_databaseLoadCts, cts)) _databaseLoadCts = null;
            cts.Dispose();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // 关闭窗口后立即停止搜索与连接加载，避免后台继续占用连接并回写已关闭窗口。
        _revision++;
        _cts?.Cancel();
        _databaseLoadCts?.Cancel();
        base.OnClosed(e);
    }

    private async void TxtKeyword_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await RunSearchAsync();
            e.Handled = true;
        }
    }

    private async void BtnSearch_Click(object? sender, RoutedEventArgs e) => await RunSearchAsync();

    private void BtnCancel_Click(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    private async Task RunSearchAsync()
    {
        if (_searching)
            return;

        if (CmbConnection.SelectedItem is not ConnectionItem connection)
        {
            TxtSummary.Text = "请先选择连接。";
            return;
        }

        string keyword = TxtKeyword.Text?.Trim() ?? string.Empty;
        if (keyword.Length == 0)
        {
            TxtSummary.Text = "请输入搜索关键字。";
            return;
        }

        if (!int.TryParse(TxtPerTable.Text, out int perTable) || perTable is < 1 or > 10000 ||
            !int.TryParse(TxtMaxTables.Text, out int maxTables) || maxTables is < 1 or > 10000)
        {
            TxtSummary.Text = "每表上限和表数上限请输入 1–10000 之间的整数。";
            return;
        }
        InvalidateResults();
        _searching = true;
        using var run = new CancellationTokenSource();
        _cts = run;
        var target = connection.Clone();
        target.Database = GetDatabase(connection);
        var context = new SearchContext(connection.Clone(), target, keyword, _revision, CaptureForm());
        _runningContext = context;
        BtnSearch.IsEnabled = false;
        BtnCancel.IsEnabled = true;
        Progress.IsVisible = true;
        ResultsTree.ItemsSource = null;
        TxtSummary.Text = "搜索中...";

        try
        {
            var options = new FullDataSearchOptions
            {
                Database = target.Database,
                Schema = string.IsNullOrWhiteSpace(TxtSchema.Text) ? null : TxtSchema.Text.Trim(),
                TextColumnsOnly = ChkTextOnly.IsChecked == true,
                IncludeViews = ChkIncludeViews.IsChecked == true,
                MaxMatchesPerTable = perTable,
                MaxTables = maxTables,
            };

            // 服务在线程池执行，进度经 Progress 封送回 UI 线程并忽略已关闭窗口。
            IProgress<string> progress = new Progress<string>(msg =>
            {
                if (IsVisible && _revision == context.Revision && !run.IsCancellationRequested && ReferenceEquals(_cts, run)) TxtProgress.Text = msg;
            });
            var result = await _searchService.SearchAsync(
                target, keyword, options, progress.Report, run.Token);

            if (!IsVisible || _revision != context.Revision || context.Form != CaptureForm()) return;
            if (run.IsCancellationRequested)
            {
                TxtSummary.Text = "搜索已取消。";
                return;
            }

            var matches = result.Tables.Where(t => t.Rows.Count > 0).ToList();
            _resultContext = context;
            ResultsTree.ItemsSource = matches;

            TxtSummary.Text = result.Error is not null
                ? $"{result.Error}（已扫描 {result.ScannedTables} 个对象，命中 {result.MatchedTables} 个对象 / {result.TotalMatches} 行，耗时 {result.ElapsedMilliseconds} ms）"
                : $"共扫描 {result.ScannedTables} 个对象，命中 {result.MatchedTables} 个对象 / {result.TotalMatches} 行，耗时 {result.ElapsedMilliseconds} ms。";
        }
        catch (OperationCanceledException)
        {
            if (IsVisible && _revision == context.Revision) TxtSummary.Text = "搜索已取消。";
        }
        catch (Exception ex)
        {
            if (IsVisible && _revision == context.Revision) TxtSummary.Text = $"搜索失败：{ex.Message}";
        }
        finally
        {
            _searching = false;
            _runningContext = null;
            _cts = null;
            BtnSearch.IsEnabled = true;
            BtnCancel.IsEnabled = false;
            Progress.IsVisible = false;
            UpdateSelection();
        }
    }

    private async void ResultsTree_DoubleTapped(object? sender, RoutedEventArgs e)
    {
        // Do not open the previously selected item when double-clicking blank tree space.
        if (e.Source is not global::Avalonia.Visual visual || !visual.GetSelfAndVisualAncestors().OfType<TreeViewItem>().Any())
            return;
        await OpenSelectedSelectAsync();
    }

    private async void BtnOpenSelect_Click(object? sender, RoutedEventArgs e) => await OpenSelectedSelectAsync();

    /// <summary>Open a match only against the exact searched route and keyword.</summary>
    private async Task OpenSelectedSelectAsync()
    {
        if (!BtnOpenSelect.IsEnabled || _resultContext is not { } context || context.Form != CaptureForm() || _openSqlCallback is null
            || ResultsTree.SelectedItem is not { } selected || string.IsNullOrWhiteSpace(context.Profile.Id))
            return;

        _opening = true;
        UpdateSelection();
        try
        {
            var saved = await _connectionService.GetConnectionByIdAsync(context.Profile.Id);
            if (!IsVisible || !ReferenceEquals(_resultContext, context) || _revision != context.Revision || context.Form != CaptureForm()
                || !ReferenceEquals(ResultsTree.SelectedItem, selected)) return;
            if (saved is null || !ScheduleConnectionBinding.Matches(saved, context.Profile.Id, ScheduleConnectionBinding.Capture(context.Profile)))
            {
                InvalidateResults();
                TxtSummary.Text = "连接配置已变更，请重新搜索；未打开 SELECT。";
                return;
            }
            if (!Enum.TryParse<DatabaseInterpreter.Model.DatabaseType>(context.Target.DatabaseType, true, out var dbType)) return;
            var table = selected as FullDataSearchTableResult ?? (selected is FullDataSearchRow row ? FindParentTable(row) : null);
            if (table is null) return;
            var sql = DefaultFullDataSearchService.BuildMatchSelectSql(dbType, table, context.Keyword, selected as FullDataSearchRow);
            if (sql is not null) _openSqlCallback(saved.Name, context.Target.Database, sql);
        }
        catch (Exception ex) { if (IsVisible && _revision == context.Revision) TxtSummary.Text = $"无法打开 SELECT：{ex.Message}"; }
        finally { _opening = false; UpdateSelection(); }
    }

    /// <summary>按行对象反查所属表结果（结果树为两级结构）。</summary>
    private FullDataSearchTableResult? FindParentTable(FullDataSearchRow row)
        => (ResultsTree.ItemsSource as IEnumerable<FullDataSearchTableResult>)
            ?.FirstOrDefault(t => t.Rows.Contains(row));

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();

}

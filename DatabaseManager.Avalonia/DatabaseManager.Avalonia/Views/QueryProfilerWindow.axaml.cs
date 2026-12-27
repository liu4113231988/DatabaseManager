using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 查询性能剖析窗口：重复执行 SQL 并分阶段计时，可选输出 EXPLAIN ANALYZE。
/// </summary>
public partial class QueryProfilerWindow : Window
{
    private readonly IQueryProfilerService _profilerService = null!;
    private readonly IDbConnectionService _connectionService = null!;
    private string? _initialConnectionName;

    private string? _initialDatabase;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _run;
    private int _revision;
    private ProfileForm? _capturedForm;

    private sealed record ProfileForm(ConnectionItem? Profile,string? Database,string? Sql,string? Runs,bool Analyze);
    private ProfileForm CaptureForm() => new(CmbConnection.SelectedItem as ConnectionItem, TxtDatabase.Text,
        TxtSql.Text, TxtRuns.Text, ChkAnalyze.IsChecked == true);

    public QueryProfilerWindow()
    {
        InitializeComponent();
    }

    public QueryProfilerWindow(IQueryProfilerService profilerService, IDbConnectionService connectionService, string? initialSql = null)
        : this()
    {
        _profilerService = profilerService;
        _connectionService = connectionService;
        CmbConnection.SelectionChanged += (_, _) =>
        {
            TxtDatabase.Text = (CmbConnection.SelectedItem as ConnectionItem)?.Database;
            InvalidateResults();
        };
        TxtSql.TextChanged += (_, _) => InvalidateResults();
        TxtRuns.TextChanged += (_, _) => InvalidateResults();
        TxtDatabase.TextChanged += (_, _) => InvalidateResults();
        ChkAnalyze.IsCheckedChanged += (_, _) => InvalidateResults();
        RunsGrid.PropertyChanged += (_, e) =>
        {
            if (e.Property != DataGrid.SelectedItemProperty) return;
            RunError.ResetView();
            RunError.Text = (RunsGrid.SelectedItem as QueryProfileRunStat)?.Error;
        };
        Closed += (_, _) => _lifetime.Cancel();

        if (!string.IsNullOrEmpty(initialSql))
        {
            TxtSql.Text = initialSql;
        }
    }

    private void InvalidateResults()
    {
        if (_capturedForm is { } captured && captured == CaptureForm()) return;
        _capturedForm = null;
        _revision++;
        _run?.Cancel();
        RunsGrid.SelectedItem = null;
        RunsGrid.ItemsSource = null;
        RunError.Text = null;
        TxtAnalyze.Text = null;
        TxtSummary.Text = "剖析参数已更改，请重新运行。";
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_connectionService is null) return;

        TxtSummary.Text = "正在读取连接...";
        try
        {
            var connections = await _connectionService.GetConnectionsAsync(_lifetime.Token);
            if (!IsVisible) return;

            CmbConnection.ItemsSource = connections;
            TxtSummary.Text = connections.Count == 0 ? "没有已保存的连接。" : string.Empty;
            SetContext(_initialConnectionName, null, _initialDatabase);
        }
        catch (Exception ex)
        {
            if (IsVisible) TxtSummary.Text = $"读取连接失败：{ex.Message}";
        }
    }

    /// <summary>预设连接与 SQL（主窗口打开时注入当前上下文）。</summary>
    public void SetContext(string? connectionName, string? sql, string? database = null)
    {
        _initialConnectionName = connectionName;
        _initialDatabase = database;
        var matches = CmbConnection.ItemsSource?.Cast<ConnectionItem>()
            .Where(c => string.Equals(c.Name, connectionName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches is { Length: 1 })
        {
            var target = matches[0];
            CmbConnection.SelectedItem = target;
            TxtDatabase.Text = string.IsNullOrWhiteSpace(database) ? target.Database : database;
        }
        else if (matches is not null && !string.IsNullOrWhiteSpace(connectionName))
        {
            CmbConnection.SelectedItem = null; TxtDatabase.Text = null;
            TxtSummary.Text = "原连接已变更或无法唯一定位，请手动选择。";
        }

        if (!string.IsNullOrEmpty(sql))
        {
            TxtSql.Text = sql;
        }
    }

    private async void BtnRun_Click(object? sender, RoutedEventArgs e)
    {
        if (CmbConnection.SelectedItem is not ConnectionItem connection)
        {
            TxtSummary.Text = "请先选择连接。";
            return;
        }

        string sql = TxtSql.Text?.Trim() ?? string.Empty;
        if (sql.Length == 0)
        {
            TxtSummary.Text = "请输入要剖析的 SQL。";
            return;
        }

        if (!int.TryParse(TxtRuns.Text, out int runs) || runs is < 1 or > 50)
        {
            TxtSummary.Text = "运行次数请输入 1–50 之间的整数。";
            return;
        }

        if (_run != null || !IsVisible) return;
        var target = connection.Clone();
        target.Database = TxtDatabase.Text ?? "";
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _run = run;
        var form = CaptureForm();
        _capturedForm = form;
        int revision = _revision;
        CmbConnection.IsEnabled = TxtSql.IsEnabled = TxtRuns.IsEnabled = ChkAnalyze.IsEnabled = false;
        BtnCancel.IsEnabled = true;
        RunsGrid.SelectedItem = null;
        RunsGrid.ItemsSource = null; TxtAnalyze.Text = null; RunError.Text = null;
        BtnRun.IsEnabled = false;
        TxtSummary.Text = $"正在剖析（{runs} 次运行）...";

        try
        {
            var result = await _profilerService.ProfileAsync(
                target, sql, runs, ChkAnalyze.IsChecked == true, run.Token);
            run.Token.ThrowIfCancellationRequested();
            if (revision != _revision || form != CaptureForm() || !IsVisible) return;

            RunsGrid.ItemsSource = result.Runs;
            TxtAnalyze.Text = result.AnalyzeText ?? string.Empty;

            var okRuns = result.Runs.Where(x => x.Error is null).ToList();
            string stats = okRuns.Count > 0
                ? $"成功 {okRuns.Count}/{result.Runs.Count} 次 · 平均 {(long)okRuns.Average(r => r.TotalMs)} ms · 最快 {okRuns.Min(r => r.TotalMs)} ms · 最慢 {okRuns.Max(r => r.TotalMs)} ms · 合计返回 {okRuns.Sum(r => (long)r.Rows)} 行（连接建立 {result.OpenMs} ms）"
                : "无成功运行。";

            TxtSummary.Text = result.Error is not null
                ? $"{result.Error} {stats}"
                : stats;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { if (IsVisible && revision == _revision) TxtSummary.Text = "已取消剖析。"; }
        catch (Exception ex)
        {
            if (IsVisible && revision == _revision) TxtSummary.Text = $"剖析失败：{ex.Message}";
        }
        finally
        {
            _run = null; BtnCancel.IsEnabled = false;
            CmbConnection.IsEnabled = TxtSql.IsEnabled = TxtRuns.IsEnabled = ChkAnalyze.IsEnabled = BtnRun.IsEnabled = true;
        }
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => _run?.Cancel();

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();
}

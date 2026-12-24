using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Ursa.Controls;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 会话与锁监控窗口：查看活动会话与阻塞链，支持终止会话（按数据库类型适配）。
/// </summary>
public partial class SessionMonitorWindow : Window
{
    private readonly IDbSessionService _sessionService = null!;
    private readonly IDbConnectionService _connectionService = null!;
    private readonly DispatcherTimer _autoRefreshTimer = null!;

    private CancellationTokenSource? _reading;
    private ConnectionItem? _snapshotProfile;
    private ConnectionItem? _snapshotTarget;
    private bool _confirming;
    private readonly CancellationTokenSource _lifetime = new();

    public SessionMonitorWindow()
    {
        InitializeComponent();
    }

    public SessionMonitorWindow(IDbSessionService sessionService, IDbConnectionService connectionService)
        : this()
    {
        _sessionService = sessionService;
        _connectionService = connectionService;

        _autoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        CmbConnection.SelectionChanged += (_, _) =>
        {
            _reading?.Cancel();
            _reading = null;
            ClearSnapshot();
            BtnRefresh.IsEnabled = CmbConnection.SelectedItem is ConnectionItem;
            TxtSummary.Text = "请刷新当前连接的会话。";
            UpdateAutoRefreshTimer();
        };
        SessionsGrid.PropertyChanged += (_, e) => { if (e.Property == DataGrid.SelectedItemProperty) UpdateSessionDetails(); };
        MonitorTabs.PropertyChanged += (_, e) => { if (e.Property == TabControl.SelectedIndexProperty) UpdateKillButton(); };
        UpdateKillButton();
        _autoRefreshTimer.Tick += async (_, _) => await RefreshAsync();
        ChkAutoRefresh.IsCheckedChanged += (_, _) => UpdateAutoRefreshTimer();
        TxtInterval.TextChanged += (_, _) => UpdateAutoRefreshTimer();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_connectionService is null) return;

        BtnRefresh.IsEnabled = false;
        TxtSummary.Text = "正在读取连接...";
        try
        {
            var connections = await _connectionService.GetConnectionsAsync(_lifetime.Token);
            if (!IsVisible) return;

            var supported = connections.Where(c => _sessionService.IsSupported(c.DatabaseType)).ToList();
            CmbConnection.ItemsSource = supported;
            BtnRefresh.IsEnabled = CmbConnection.SelectedItem is ConnectionItem;
            TxtSummary.Text = supported.Count == 0 ? "没有支持会话监控的连接（SQLite 不支持）。" : string.Empty;
        }
        catch (Exception ex)
        {
            if (IsVisible) TxtSummary.Text = $"读取连接失败：{ex.Message}";
        }
    }

    private void UpdateAutoRefreshTimer()
    {
        int seconds = int.TryParse(TxtInterval.Text, out int s) ? Math.Clamp(s, 3, 600) : 10;
        _autoRefreshTimer.Interval = TimeSpan.FromSeconds(seconds);

        if (ChkAutoRefresh.IsChecked == true && CmbConnection.SelectedItem is ConnectionItem)
        {
            if (!_autoRefreshTimer.IsEnabled)
            {
                _autoRefreshTimer.Start();
            }
        }
        else
        {
            _autoRefreshTimer.Stop();
        }
    }

    private async void BtnRefresh_Click(object? sender, RoutedEventArgs e) => await RefreshAsync();

    private void UpdateSessionDetails()
    {
        SessionSql.ResetView();
        if (_snapshotProfile is not null && SessionsGrid.SelectedItem is DbSessionInfo selected)
        {
            SessionDetailsTitle.Text = $"会话 {selected.SessionId} · {selected.User} · {selected.Database} / 当前 SQL";
            SessionSql.Text = selected.CurrentSql;
        }
        else
        {
            SessionDetailsTitle.Text = "当前 SQL";
            SessionSql.Text = string.Empty;
        }
        UpdateKillButton();
    }

    private void UpdateKillButton() => BtnKill.IsEnabled = MonitorTabs.SelectedIndex == 0 && !_confirming && _reading is null && _snapshotProfile is not null &&
        ReferenceEquals(_snapshotProfile, CmbConnection.SelectedItem) && SessionsGrid.SelectedItem is DbSessionInfo { SessionId.Length: > 0 };

    private void ClearSnapshot()
    {
        _snapshotProfile = null; _snapshotTarget = null;
        SessionsGrid.SelectedItem = null;
        SessionsGrid.ItemsSource = null;
        LocksGrid.ItemsSource = null;
        UpdateSessionDetails();
    }

    private async Task RefreshAsync()
    {
        if (CmbConnection.SelectedItem is not ConnectionItem connection)
        {
            TxtSummary.Text = "请先选择连接。";
            return;
        }

        if (_reading is not null || _confirming || !IsVisible) return;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _reading = read;
        BtnRefresh.IsEnabled = false;
        _snapshotProfile = null;
        UpdateSessionDetails();
        TxtSummary.Text = "正在读取会话...";

        try
        {
            var target = connection.Clone();
            var snapshot = await _sessionService.GetSnapshotAsync(target, read.Token);
            if (read.IsCancellationRequested || !ReferenceEquals(_reading, read)) return;
            _snapshotProfile = connection; _snapshotTarget = target;
            SessionsGrid.SelectedItem = null;

            SessionsGrid.ItemsSource = snapshot.Sessions;
            LocksGrid.ItemsSource = snapshot.Locks;
            UpdateSessionDetails();

            TxtSummary.Text = snapshot.Error is not null
                ? $"会话 {snapshot.Sessions.Count} 个；{snapshot.Error}"
                : $"会话 {snapshot.Sessions.Count} 个，锁/阻塞 {snapshot.Locks.Count} 条。";
        }
        catch (Exception ex)
        {
            if (!read.IsCancellationRequested && ReferenceEquals(_reading, read)) { ClearSnapshot(); TxtSummary.Text = $"读取失败：{ex.Message}"; }
        }
        finally
        {
            if (ReferenceEquals(_reading, read)) { _reading = null; BtnRefresh.IsEnabled = true; UpdateKillButton(); }
        }
    }

    private async void BtnKill_Click(object? sender, RoutedEventArgs e)
    {
        if (MonitorTabs.SelectedIndex != 0 || _confirming || !IsVisible || CmbConnection.SelectedItem is not ConnectionItem profile ||
            !ReferenceEquals(profile, _snapshotProfile) || SessionsGrid.SelectedItem is not DbSessionInfo session ||
            string.IsNullOrWhiteSpace(session.SessionId) || _reading is not null) return;
        if (_snapshotTarget is not { } target || string.IsNullOrWhiteSpace(target.Id))
        {
            TxtSummary.Text = "无法验证会话的连接，请重新选择连接并刷新。";
            return;
        }
        var snapshot = SessionsGrid.ItemsSource;
        _confirming = true;
        UpdateKillButton();
        bool refresh = false;
        try
        {
            if (!await ConfirmDialog.ShowAsync(this, "终止会话",
                $"连接：{target.Name} / {target.Database}\n会话：{session.SessionId}（用户：{session.User}）\n终止会回滚未完成事务，不可撤销。是否继续？")) return;
            if (!IsVisible || MonitorTabs.SelectedIndex != 0 || _lifetime.IsCancellationRequested || !ReferenceEquals(profile, _snapshotProfile) ||
                !ReferenceEquals(snapshot, SessionsGrid.ItemsSource) || !ReferenceEquals(session, SessionsGrid.SelectedItem)) return;
            var saved = await _connectionService.GetConnectionByIdAsync(target.Id!, _lifetime.Token);
            if (!IsVisible || MonitorTabs.SelectedIndex != 0 || _lifetime.IsCancellationRequested || !ReferenceEquals(profile, _snapshotProfile) ||
                !ReferenceEquals(snapshot, SessionsGrid.ItemsSource) || !ReferenceEquals(session, SessionsGrid.SelectedItem)) return;
            if (saved is null || !ScheduleConnectionBinding.Matches(saved, target.Id, ScheduleConnectionBinding.Capture(target)))
            {
                ClearSnapshot(); TxtSummary.Text = "连接配置已变更，未终止会话；请重新加载连接并刷新。";
                return;
            }
            var (success, error) = await _sessionService.KillSessionAsync(saved.Clone(), session.SessionId, _lifetime.Token);
            if (!IsVisible || !ReferenceEquals(profile, _snapshotProfile)) return;
            if (success) { await ShowInfoAsync($"已终止会话 {session.SessionId}。"); refresh = true; }
            else await ShowErrorAsync($"终止失败：{error}");
        }
        catch (Exception ex) { if (IsVisible && !_lifetime.IsCancellationRequested) TxtSummary.Text = $"终止会话失败：{ex.Message}"; }
        finally { _confirming = false; UpdateKillButton(); }
        if (refresh) await RefreshAsync();
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        _autoRefreshTimer?.Stop();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _autoRefreshTimer?.Stop();
        _lifetime.Cancel();
        _reading = null;
        base.OnClosed(e);
    }

    private Task ShowInfoAsync(string message)
        => MessageBox.ShowAsync(this, message, "提示", MessageBoxIcon.Information, MessageBoxButton.OK);

    private Task ShowErrorAsync(string message)
        => MessageBox.ShowAsync(this, message, "错误", MessageBoxIcon.Error, MessageBoxButton.OK);
}

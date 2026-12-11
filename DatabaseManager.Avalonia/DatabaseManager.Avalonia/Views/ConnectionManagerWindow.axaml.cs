using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;
using Ursa.Controls;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 连接管理窗口（对应原 WinForms <c>frmDbConnectionManage</c>）。
/// 按数据库类型展示连接列表，支持新增 / 编辑 / 删除 / 刷新。
/// </summary>
public partial class ConnectionManagerWindow : Window
{
    private readonly ConnectionManagerViewModel _vm;
    private readonly CancellationTokenSource _lifetime = new();

    public Func<ConnectionItem, string?>? GetSaveBlockReason { get; init; }

    public ConnectionManagerWindow(ConnectionManagerViewModel vm)
    {
        InitializeComponent();

        _vm = vm;
        DataContext = _vm;

        ComboDatabaseType.ItemsSource = _vm.DatabaseTypes;
        ComboDatabaseType.SelectedItem = _vm.SelectedDatabaseType;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await _vm.RefreshAsync(_lifetime.Token);
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private async void ComboDatabaseType_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        _vm.SelectedDatabaseType = ComboDatabaseType.SelectedItem as string ?? string.Empty;
        if (IsVisible) await _vm.RefreshAsync(_lifetime.Token);
    }

    private async void BtnRefresh_Click(object? sender, RoutedEventArgs e)
    {
        _vm.SelectedDatabaseType = ComboDatabaseType.SelectedItem as string ?? string.Empty;
        await _vm.RefreshAsync(_lifetime.Token);
    }

    private async void BtnAdd_Click(object? sender, RoutedEventArgs e)
    {
        var item = _vm.CreateNew();
        item.DatabaseType = ComboDatabaseType.SelectedItem as string ?? _vm.SelectedDatabaseType;

        var dialog = new ConnectWindow(_vm, item) { DataContext = _vm };
        var result = await dialog.ShowDialog<object?>(this);
        if (IsVisible && dialog.Result is not null)
        {
            await _vm.RefreshAsync(_lifetime.Token);
        }
    }

    private async void BtnEdit_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _vm.SelectedConnection;
        if (selected is null)
        {
            await ShowInfoAsync("请先选择一条连接。");
            return;
        }

        // ConnectWindow edits its own copy. Passing the full item keeps SSH and file-mode settings.
        var dialog = new ConnectWindow(_vm, selected) { DataContext = _vm, GetSaveBlockReason = GetSaveBlockReason };
        var result = await dialog.ShowDialog<object?>(this);
        if (IsVisible && dialog.Result is not null)
        {
            await _vm.RefreshAsync(_lifetime.Token);
        }
    }

    private async void BtnDelete_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _vm.SelectedConnection;
        if (selected is null)
        {
            await ShowInfoAsync("请先选择一条连接。");
            return;
        }

        if (await ConfirmDialog.ShowAsync(this, "确认删除", $"确定删除连接“{selected.Name}”吗？"))
        {
            await _vm.DeleteAsync(new[] { selected });
        }
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private async Task ShowInfoAsync(string message)
        => await MessageBox.ShowAsync(this, message, "提示", MessageBoxIcon.Information, MessageBoxButton.OK);
}

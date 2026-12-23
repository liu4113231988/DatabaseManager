using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Views;

/// <summary>查询历史窗口：浏览历史执行记录并插入到编辑器。</summary>
public partial class QueryHistoryWindow : Window
{
    private readonly QueryHistoryViewModel? _vm;

    public QueryHistoryWindow()
    {
        InitializeComponent();
    }

    public QueryHistoryWindow(QueryHistoryViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
        vm.ConfirmClear = all => ConfirmDialog.ShowAsync(this, all ? "清空全部查询历史" : "清理未收藏历史",
            all ? "将永久删除全部查询历史，包括收藏和不在当前列表中的记录。是否继续？"
                : "将删除全部未收藏的查询历史，不限当前筛选；收藏记录会保留。是否继续？");
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _vm?.RefreshCommand.Execute(null);
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm?.Close();
        base.OnClosed(e);
    }

    private void Filter_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null) return;
        e.Handled = true;
        _vm.RefreshCommand.Execute(null);
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

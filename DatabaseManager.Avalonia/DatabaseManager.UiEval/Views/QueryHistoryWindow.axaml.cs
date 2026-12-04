using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.UiEval.Views;

/// <summary>从主应用迁移的查询历史窗口样例：DataGrid + 过滤 + 详情面板。</summary>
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
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _vm?.RefreshCommand.Execute(null);
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

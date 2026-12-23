using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.Avalonia.Controls;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 浮动查询结果窗口：绑定同一个 QueryTabViewModel（行/筛选/分页实时同步），
/// 关闭时回调恢复主窗口停靠的结果区。
/// </summary>
public partial class FloatingResultWindow : Window
{
    private readonly QueryTabViewModel _tab;
    private readonly Action _onDockBack;
    private bool _columnsPending;

    public FloatingResultWindow(QueryTabViewModel tab, Action onDockBack)
    {
        InitializeComponent();

        _tab = tab;
        _onDockBack = onDockBack;

        DataContext = tab;
        Title = $"查询结果（浮动）- {tab.Title}";
        _tab.Columns.CollectionChanged += ColumnsChanged;
        _tab.PropertyChanged += TabChanged;
        Closed += (_, _) =>
        {
            _tab.Columns.CollectionChanged -= ColumnsChanged;
            _tab.PropertyChanged -= TabChanged;
            _onDockBack();
        };
    }

    private void FloatingGrid_AttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is DataGrid grid)
        {
            ResultGridHelper.RebuildColumns(grid, _tab);
        }
    }

    private void ColumnsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueColumns();

    private void TabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(QueryTabViewModel.IsResultEditable) or nameof(QueryTabViewModel.HasResult))
            QueueColumns();
    }

    private void QueueColumns()
    {
        if (_columnsPending) return;
        _columnsPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _columnsPending = false;
            if (IsVisible) ResultGridHelper.RebuildColumns(FloatingGrid, _tab);
        }, DispatcherPriority.Render);
    }

    private void GridContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not DataGrid grid) return;
        var menu = new ContextMenu();
        ResultGridHelper.AddCellActions(menu, grid, _tab, e);
        menu.Open(grid);
        e.Handled = true;
    }

    private void DockBack_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

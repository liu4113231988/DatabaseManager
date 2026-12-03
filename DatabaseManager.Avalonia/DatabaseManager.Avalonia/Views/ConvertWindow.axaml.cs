using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;
using MsBox.Avalonia;
using MsBox.Avalonia.Enums;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 数据库转换窗口（阶段 4）。对应原 WinForms <c>frmConvert</c>。
/// 选择源/目标连接与转换模式，支持 Schema 映射 / Schema 预览，执行跨库结构/数据转换并展示反馈日志。
/// </summary>
public partial class ConvertWindow : Window
{
    private readonly ConvertViewModel? _vm;
    private bool _closeConfirmed;

    public ConvertWindow()
    {
        InitializeComponent();
    }

    public ConvertWindow(ConvertViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        ComboSource.SelectionChanged += ComboSource_SelectionChanged;
        ComboTarget.SelectionChanged += ComboTarget_SelectionChanged;
        ComboMode.SelectionChanged += ComboMode_SelectionChanged;

        if (_vm is not null)
        {
            _vm.Logs.CollectionChanged += Logs_CollectionChanged;
        }

        await RefreshAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm?.CancelConnectionRefresh();
        base.OnClosed(e);

        ComboSource.SelectionChanged -= ComboSource_SelectionChanged;
        ComboTarget.SelectionChanged -= ComboTarget_SelectionChanged;
        ComboMode.SelectionChanged -= ComboMode_SelectionChanged;

        if (_vm is not null)
        {
            _vm.Logs.CollectionChanged -= Logs_CollectionChanged;
        }
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            ScrollLogsToEnd();
        }
    }

    private void MainTabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // XAML 初始化阶段也可能触发选择变更，此时控件字段尚未赋值，不能访问 MainTabs。
        // 切换到“转换日志”页时，直接定位到最新日志。
        if (sender is TabControl { SelectedIndex: 1 })
        {
            ScrollLogsToEnd();
        }
    }

    /// <summary>把日志列表滚动到底部；延后到布局完成后执行，确保新增项已生成容器。</summary>
    private void ScrollLogsToEnd()
    {
        if (_vm is null || _vm.Logs.Count == 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_vm.Logs.Count > 0)
            {
                LogList.ScrollIntoView(_vm.Logs[^1]);
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 转换任务尚未完成时关闭窗口给出提示，避免用户误以为任务已结束：
    /// 「是」取消任务并关闭；「否」任务在后台继续并关闭（可在任务中心查看）；「取消」留在窗口。
    /// </summary>
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (e.Cancel || _closeConfirmed || _vm is not { IsConverting: true })
            return;

        e.Cancel = true;

        var box = MessageBoxManager.GetMessageBoxStandard(
            "转换任务尚未完成",
            "转换任务仍在执行中。\n\n「是」取消任务并关闭窗口；\n「否」让任务在后台继续并在任务中心查看进度；\n「取消」留在当前窗口。",
            ButtonEnum.YesNoCancel,
            MsBox.Avalonia.Enums.Icon.Warning);

        var result = await box.ShowWindowDialogAsync(this);

        if (result == ButtonResult.Cancel)
            return;

        if (result == ButtonResult.Yes)
        {
            _vm.CancelExecuteCommand.Execute(null);
        }

        _closeConfirmed = true;
        Close();
    }

    private async Task RefreshAsync()
    {
        if (_vm is null || !await _vm.RefreshConnectionsAsync() || !IsVisible)
            return;

        LoadConnections();
        LoadModes();
    }

    private void LoadConnections()
    {
        if (_vm is null) return;
        ComboSource.ItemsSource = _vm.Connections;
        ComboSource.ItemTemplate = new FuncDataTemplate<ConnectionItem>((item, _) =>
            new TextBlock { Text = item?.Description ?? string.Empty });

        ComboTarget.ItemsSource = _vm.Connections;
        ComboTarget.ItemTemplate = new FuncDataTemplate<ConnectionItem>((item, _) =>
            new TextBlock { Text = item?.Description ?? string.Empty });

        // 同步 VM 当前选中的连接。
        ComboSource.SelectedItem = _vm.SourceConnection;
        ComboTarget.SelectedItem = _vm.TargetConnection;
    }

    private void LoadModes()
    {
        if (_vm is null) return;
        ComboMode.ItemsSource = _vm.Modes;
        ComboMode.ItemTemplate = new FuncDataTemplate<ConvertModeOption>((item, _) =>
            new TextBlock { Text = item?.DisplayName ?? string.Empty });

        ComboMode.SelectedItem = _vm.SelectedMode;
    }

    private void ComboSource_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SourceConnection = ComboSource.SelectedItem as ConnectionItem;
    }

    private void ComboTarget_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        _vm.TargetConnection = ComboTarget.SelectedItem as ConnectionItem;
    }

    private void ComboMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SelectedMode = ComboMode.SelectedItem as ConvertModeOption;
    }

    /// <summary>打开 Schema 映射窗口（对应原 frmSchemaMapping）。</summary>
    private async void BtnSchemaMapping_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.SourceConnection is null || _vm.TargetConnection is null)
        {
            _vm.StatusMessage = "请先选择源连接和目标连接。";
            return;
        }

        // 先加载 Schema 列表与自动映射。
        await _vm.LoadSchemaMappingsCommand.ExecuteAsync(null);

        var dialog = new SchemaMappingWindow(_vm);
        await dialog.ShowDialog<object?>(this);
    }

    private async void BtnRefresh_Click(object? sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

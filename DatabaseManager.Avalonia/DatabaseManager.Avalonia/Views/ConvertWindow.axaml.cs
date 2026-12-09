using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;


namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 数据库转换窗口（阶段 4）。对应原 WinForms <c>frmConvert</c>。
/// 选择源/目标连接与转换模式，支持 Schema 映射 / Schema 预览，执行跨库结构/数据转换并展示反馈日志。
/// </summary>
public partial class ConvertWindow : Window
{
    private readonly ConvertViewModel? _vm;
    private bool _closeConfirmed;
    private bool _logScrollPending;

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
            LogEditor.Text = string.Join(Environment.NewLine, _vm.Logs);
            PreviewSqlEditor.Text = _vm.PreviewSql;
            _vm.Logs.CollectionChanged += Logs_CollectionChanged;
            _vm.PropertyChanged += ViewModel_PropertyChanged;
        }

        await RefreshAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm?.CancelConnectionRefresh();
        _vm?.LoadSourceObjectsCommand.Cancel();
        base.OnClosed(e);

        ComboSource.SelectionChanged -= ComboSource_SelectionChanged;
        ComboTarget.SelectionChanged -= ComboTarget_SelectionChanged;
        ComboMode.SelectionChanged -= ComboMode_SelectionChanged;

        if (_vm is not null)
        {
            _vm.Logs.CollectionChanged -= Logs_CollectionChanged;
            _vm.PropertyChanged -= ViewModel_PropertyChanged;
        }
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_vm is null) return;

        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { } items)
        {
            var document = LogEditor.Document;
            var separator = document.TextLength == 0 ? string.Empty : Environment.NewLine;
            document.Insert(document.TextLength, separator + string.Join(Environment.NewLine, items.Cast<string>()));
            ScrollLogsToEnd();
        }
        else
        {
            LogEditor.Text = string.Join(Environment.NewLine, _vm.Logs);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConvertViewModel.IsConverting) && _vm is { IsConverting: true })
        {
            MainTabs.SelectedItem = LogTab;
        }
        else if (e.PropertyName == nameof(ConvertViewModel.PreviewSql) && _vm is not null)
        {
            PreviewSqlEditor.Text = _vm.PreviewSql;
        }
        else if (e.PropertyName == nameof(ConvertViewModel.HasPreview) && _vm is { HasPreview: true })
        {
            PreviewContentTabs.SelectedIndex = _vm.PreviewTables.Count == 0 ? 1 : 0;
            MainTabs.SelectedItem = PreviewTab;
        }
    }

    private void MainTabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // XAML 初始化阶段也可能触发选择变更，此时控件字段尚未赋值，不能访问 MainTabs。
        // 切换到“转换日志”页时，直接定位到最新日志。
        if (ReferenceEquals(sender, e.Source) && sender is TabControl tabs && LogTab is not null && tabs.SelectedItem == LogTab)
        {
            ScrollLogsToEnd();
        }
    }

    private void ScrollLogsToEnd()
    {
        if (_logScrollPending || _vm is null || _vm.Logs.Count == 0 || MainTabs?.SelectedItem != LogTab)
            return;

        _logScrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _logScrollPending = false;
            if (IsVisible && MainTabs.SelectedItem == LogTab &&
                !LogEditor.IsKeyboardFocusWithin && LogEditor.SelectionLength == 0)
            {
                LogEditor.ScrollToEnd();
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

        var result = await ConfirmDialog.ShowWithCancelAsync(
            this,
            "转换任务尚未完成",
            "转换任务仍在执行中。\n\n「是」取消任务并关闭窗口；\n「否」让任务在后台继续并在任务中心查看进度；\n「取消」留在当前窗口。");

        if (result is null)
            return;

        if (result == true)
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

        await _vm.EnsureSchemaMappingsLoadedAsync();

        var dialog = new SchemaMappingWindow(_vm);
        await dialog.ShowDialog<object?>(this);
        _vm.InvalidatePreviewIfMappingsChanged();
    }

    private async void BtnExecute_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is { } vm && vm.ExecuteCommand.CanExecute(null)
            && (!vm.HasPreview || vm.PreviewTables.Count == 0 || PreviewGrid.CommitEdit()))
        {
            await vm.ExecuteCommand.ExecuteAsync(null);
        }
    }

    private async void BtnCopyLogs_Click(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } clipboard && LogEditor.Document.TextLength > 0)
        {
            await clipboard.SetTextAsync(LogEditor.Text);
        }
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

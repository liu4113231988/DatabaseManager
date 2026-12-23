using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Controls;
using DatabaseManager.Avalonia.Views.Workbench;
using Microsoft.Extensions.DependencyInjection;
using Semi.Avalonia;
using Ursa.Controls;

namespace DatabaseManager.Avalonia.Views;

public partial class MainWindow : Window
{
    /// <summary>SqlEditor 需要的强类型对象树入口，避免 XAML 中通过 object DataContext 反射绑定。</summary>
    public ObjectsExplorerViewModel? ObjectsExplorer => (DataContext as MainWindowViewModel)?.ObjectsExplorer;

    private IServiceProvider? _services;
    private QueryTabViewModel? _currentQueryTab;
    private bool _resultGridRebuildPending;
    private DispatcherTimer? _scheduleTimer;
    private DispatcherTimer? _treeFilterDebounceTimer;
    private readonly HashSet<TreeViewItem> _pendingTreeSpacingItems = new();
    private bool _treeSpacingFlushPending;
    private bool _restoreMaximizedAfterFirstRender;
    private readonly ObjectTreeDragDropHelper _objectTreeDragDrop;
    private WindowLayoutHelper? _layoutHelper;
    private readonly CancellationTokenSource _connectionLoading = new();

    public MainWindow()
    {
        System.Diagnostics.Trace.WriteLine("startup|window-xaml-start");
        InitializeComponent();
        System.Diagnostics.Trace.WriteLine("startup|window-xaml-end");

        // Avalonia 12 Fluent 的 TreeViewItem 模板中，展开箭头容器（PART_ExpandCollapseChevronContainer）
        // 的 12,0,12,0 Margin 是主题在代码中设置的本地值，样式无法覆盖；导致对象树根节点左侧
        // 有约 36px 的死空隙。这里在容器就绪后用本地值将其收紧（层级缩进来自模板嵌套，不受影响）。
        ObjectsTree.ContainerPrepared += ObjectsTree_ContainerPrepared;

        // 对象树拖拽源 + 悬停自动展开行为（内部用 handledEventsToo:true 接收被 TreeViewItem 处理的按下事件）。
        _objectTreeDragDrop = new ObjectTreeDragDropHelper(ObjectsTree);
    }

    private void ObjectsTree_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not TreeViewItem item)
            return;

        // 模板部件在容器准备时尚未实例化，延后到下一帧；同帧准备的多个容器合并为一次 Dispatcher 回调。
        if (_pendingTreeSpacingItems.Add(item) && !_treeSpacingFlushPending)
        {
            _treeSpacingFlushPending = true;
            Dispatcher.UIThread.Post(FlushTreeItemSpacing, DispatcherPriority.Loaded);
        }
    }

    private void FlushTreeItemSpacing()
    {
        _treeSpacingFlushPending = false;
        if (_pendingTreeSpacingItems.Count == 0)
            return;

        var items = _pendingTreeSpacingItems.ToArray();
        _pendingTreeSpacingItems.Clear();
        foreach (var item in items)
        {
            TightenTreeItemLeftSpacing(item);
        }
    }

    private static void TightenTreeItemLeftSpacing(TreeViewItem item)
    {
        foreach (var d in item.GetVisualDescendants())
        {
            switch (d.Name)
            {
                case "PART_ExpandCollapseChevronContainer":
                    ((Layoutable)d).Margin = new Thickness(0, 0, 2, 0);
                    break;
                case "PART_HeaderPresenter":
                    ((Layoutable)d).Margin = new Thickness(0);
                    break;
            }
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        System.Diagnostics.Trace.WriteLine("startup|opened-start");
        base.OnOpened(e);

        _services = (Application.Current as App)?.Services;

        if (DataContext is MainWindowViewModel vm)
        {
            // 设置关闭标签页的回调（用于显示未保存提示）
            vm.RequestCloseTab = RequestCloseTabAsync;
            vm.QueryEditor.RequestAutoCommitConfirmation = RequestAutoCommitConfirmationAsync;
            foreach (var tab in vm.QueryTabs)
            {
                tab.RequestDangerousExecution = RequestDangerousExecutionAsync;
                tab.RequestIndependentSave = RequestIndependentSaveAsync;
                tab.RequestLocateRow = LocateRowInResultGrid;
            }

            vm.QueryTabs.CollectionChanged += (_, args) =>
            {
                // 关闭标签时同步关闭其结果浮动窗口，避免窗口继续持有已移除的标签 VM。
                if (args.OldItems is not null)
                {
                    foreach (var item in args.OldItems.OfType<QueryTabViewModel>())
                    {
                        if (_floatingResults.Remove(item.TabId, out var floating))
                        {
                            item.IsResultFloating = false;
                            floating.Close();
                        }
                    }
                }

                foreach (var item in args.NewItems?.OfType<QueryTabViewModel>() ?? Enumerable.Empty<QueryTabViewModel>())
                {
                    item.RequestDangerousExecution = RequestDangerousExecutionAsync;
                    item.RequestIndependentSave = RequestIndependentSaveAsync;
                    item.RequestLocateRow = LocateRowInResultGrid;
                }
            };

            // 监听当前查询标签的列变化，动态重建 DataGrid 列。
            RefreshQueryTabColumnListener();

            // 监听 SelectedQueryTab 变化以切换 DataGrid 列监听目标。
            vm.PropertyChanged += MainWindow_PropertyChanged;

            // 通过路由事件监听 TreeViewItem 展开，实现点击展开箭头时的按需懒加载（对齐 dbeaver）。
            ObjectsTree.AddHandler(TreeViewItem.ExpandedEvent, ObjectsTree_Item_Expanded);
            ObjectsTree.AddHandler(TreeViewItem.CollapsedEvent, ObjectsTree_Item_Collapsed);

            // 监听对象树选中变化，更新 Schema 选择器上下文。
            ObjectsTree.SelectionChanged += ObjectsTree_SelectionChanged;

            // 为多目标控件注册拖放：对象树节点可拖到搜索框、过滤器值等。
            RegisterTextDropTarget(TreeFilterBox, replaceContent: true);

            // TabControl 内的过滤器控件（QueryFilterBar/Value/Column）按标签页懒加载，
            // 在 TabControl 的 SelectionChanged 里每次给当前可见标签页注册。
            QueryTabsControl.SelectionChanged += (_, _) => RegisterCurrentTabFilterDropTargets();
        }

        // 任务中心接线：状态栏计数 + 完成/失败 Toast 通知。
        System.Diagnostics.Trace.WriteLine("startup|event-wiring-end");
        _taskCenter = _services?.GetService<ITaskCenterService>();
        if (_taskCenter is not null)
        {
            ToastHost.ItemsSource = _toasts;
            _taskCenter.TaskFinished += TaskCenter_TaskFinished;
            _taskCenter.RunsChanged += TaskCenter_RunsChanged;
            UpdateRunningTaskCount();
        }

        // 恢复窗口布局（大小/位置/左栏宽度；位置钳制到可见屏幕）。
        RestoreWindowLayout();

        // 应用持久化的主题外观与字体缩放。
        _appSettings = _services?.GetService<IAppSettingsService>();
        if (_appSettings is { } appSettings)
        {
            ApplyThemeMode(appSettings.Settings.ThemeMode);
            ApplyFontScale(appSettings.Settings.FontScale);
        }

        // 跟随系统模式下，系统切换高对比/深浅时实时重解析主题。
        _platformSettings = Application.Current?.PlatformSettings;
        if (_platformSettings is not null)
        {
            _platformSettings.ColorValuesChanged += PlatformSettings_ColorValuesChanged;
        }

        // 最大化会扩展原生客户区。将其放到首帧布局/绘制之后，避免启动时短暂露出尚未重绘的黑色区域。
        System.Diagnostics.Trace.WriteLine("startup|appearance-end");
        if (_restoreMaximizedAfterFirstRender)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _restoreMaximizedAfterFirstRender = false;
                WindowState = global::Avalonia.Controls.WindowState.Maximized;
            }, DispatcherPriority.Background);
        }

        // 任务定时调度：每 30 秒检查到期计划（经任务中心执行，UI 线程触发）。
        var scheduleService = _services?.GetService<IScheduleService>();
        if (scheduleService is not null)
        {
            _scheduleTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(30), DispatcherPriority.Background,
                (_, _) => scheduleService.CheckAndRunDue(DateTime.Now));
            _scheduleTimer.Start();
        }
        System.Diagnostics.Trace.WriteLine("startup|opened-end");
        if (DataContext is MainWindowViewModel workspace)
        {
            AppExceptionHandler.Run(async () =>
            {
                System.Diagnostics.Trace.WriteLine("startup|viewmodel-initialize-start");
                await workspace.InitializeAsync(_connectionLoading.Token);
                System.Diagnostics.Trace.WriteLine("startup|viewmodel-initialize-end");
            }, "加载工作区");
        }
    }

    private IAppSettingsService? _appSettings;

    /// <summary>
    /// 解析主题变体：设置页的高对比固定 NightSky；跟随系统时若系统开启高对比，
    /// 按系统深浅映射 Semi 的 NightSky（深）/ Desert（浅）。
    /// </summary>
    private static ThemeVariant ResolveThemeVariant(string mode)
    {
        switch (mode)
        {
            case ThemeModes.Light:
                return ThemeVariant.Light;
            case ThemeModes.Dark:
                return ThemeVariant.Dark;
            case ThemeModes.HighContrast:
                return SemiTheme.NightSky;
        }

        if (Application.Current?.PlatformSettings?.GetColorValues() is { } colors
            && colors.ContrastPreference == ColorContrastPreference.High)
        {
            return colors.ThemeVariant == PlatformThemeVariant.Dark ? SemiTheme.NightSky : SemiTheme.Desert;
        }

        return ThemeVariant.Default;
    }

    private IPlatformSettings? _platformSettings;

    private void PlatformSettings_ColorValuesChanged(object? sender, PlatformColorValues e)
    {
        if (_appSettings is not { } settings || settings.Settings.ThemeMode != ThemeModes.System)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyThemeMode(ThemeModes.System));
    }

    /// <summary>应用主题外观（跟随系统/亮色/深色/高对比）并持久化。</summary>
    private void ApplyThemeMode(string mode)
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        app.RequestedThemeVariant = ResolveThemeVariant(mode);

        if (_appSettings is { } settings && !string.Equals(settings.Settings.ThemeMode, mode, StringComparison.Ordinal))
        {
            settings.Settings.ThemeMode = mode;
            settings.Save();
        }
    }

    /// <summary>应用主工作区字体缩放并持久化。</summary>
    private void ApplyFontScale(double scale)
    {
        RootScaler.LayoutTransform = scale is >= 0.5 and <= 2 && Math.Abs(scale - 1.0) > 0.001
            ? new ScaleTransform(scale, scale)
            : null;

        if (_appSettings is { } settings && Math.Abs(settings.Settings.FontScale - scale) > 0.001)
        {
            settings.Settings.FontScale = scale;
            settings.Save();
        }
    }

    /// <summary>外观菜单（跟随系统/亮色/深色/高对比）。</summary>
    private void Appearance_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var (label, mode) in new[]
                 {
                     ("跟随系统", ThemeModes.System),
                     ("亮色", ThemeModes.Light),
                     ("深色", ThemeModes.Dark),
                     ("高对比", ThemeModes.HighContrast),
                 })
        {
            var item = new MenuItem { Header = label, Tag = mode };
            item.Click += (_, _) => ApplyThemeMode(mode);
            menu.Items.Add(item);
        }

        menu.Open(AppearanceButton);
    }

    /// <summary>字体缩放菜单（90/100/110/125%）。</summary>
    private void FontScale_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var scale in new[] { 0.9, 1.0, 1.1, 1.25 })
        {
            var captured = scale;
            var item = new MenuItem { Header = $"{scale * 100:0}%", Tag = scale };
            item.Click += (_, _) => ApplyFontScale(captured);
            menu.Items.Add(item);
        }

        menu.Open(FontScaleButton);
    }

    private ITaskCenterService? _taskCenter;
    private readonly System.Collections.ObjectModel.ObservableCollection<ToastItem> _toasts = new();

    private void TaskCenter_TaskFinished(TaskRun run)
    {
        var (title, accent) = run.State switch
        {
            TaskRunState.Completed => ("任务完成", "#169B62"),
            TaskRunState.Failed => ("任务失败", "#C44545"),
            _ => ("任务已取消", "#D97706"),
        };

        ShowToast(title, $"{run.Title}\n{run.ResultSummary}", accent);
        UpdateRunningTaskCount();
    }

    private void TaskCenter_RunsChanged() => UpdateRunningTaskCount();

    private void UpdateRunningTaskCount()
    {
        var count = _taskCenter?.RunningCount ?? 0;
        RunningTasksText.Text = count > 0 ? $"任务：{count} 运行中" : "任务：无运行中";
    }

    private void ShowToast(string title, string message, string accentColor)
    {
        var toast = new ToastItem { Title = title, Message = message, Accent = accentColor };

        Dispatcher.UIThread.Post(() =>
        {
            _toasts.Insert(0, toast);
            while (_toasts.Count > 3)
            {
                _toasts.RemoveAt(_toasts.Count - 1);
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (_, _) =>
            {
                _toasts.Remove(toast);
                timer.Stop();
            };
            timer.Start();
        });
    }

    /// <summary>打开任务中心窗口。</summary>
    private void MenuTaskCenter_Click(object? sender, RoutedEventArgs e)
    {
        OpenTaskCenter();
    }

    /// <summary>对象搜索框回车：深度搜索元数据并在搜索窗口展示。</summary>
    private async void TreeFilterBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await RunTreeFilterSearchAsync();
        }
    }

    /// <summary>对象搜索框输入变化：就地过滤对象树（不匹配节点隐藏，自动展开匹配父级；清空恢复）。
    /// 输入 dbm:// URI 期间不过滤（避免 URI 未输完时把树过滤成空）。</summary>
    private void TreeFilterBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var text = TreeFilterBox.Text;
        if (!string.IsNullOrWhiteSpace(text)
            && text.TrimStart().StartsWith(DatabaseManager.AppCore.Common.DbObjectUri.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            StopTreeFilterDebounce();
            vm.ObjectsExplorer.ClearTreeFilter();
            return;
        }

        // 清空关键字时立即恢复整棵树，避免退格过程中长时间保持过滤态。
        if (string.IsNullOrWhiteSpace(text))
        {
            StopTreeFilterDebounce();
            vm.ObjectsExplorer.ApplyTreeFilter(null);
            return;
        }

        // 连续键入期间合并为一次过滤，避免每个字符都全量遍历并重排整棵对象树。
        _treeFilterDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _treeFilterDebounceTimer.Tick -= TreeFilterDebounceTimer_Tick;
        _treeFilterDebounceTimer.Tick += TreeFilterDebounceTimer_Tick;
        _treeFilterDebounceTimer.Stop();
        _treeFilterDebounceTimer.Start();
    }

    private void StopTreeFilterDebounce()
    {
        _treeFilterDebounceTimer?.Stop();
    }

    private void TreeFilterDebounceTimer_Tick(object? sender, EventArgs e)
    {
        StopTreeFilterDebounce();
        if (DataContext is MainWindowViewModel vm)
            vm.ObjectsExplorer.ApplyTreeFilter(TreeFilterBox.Text);
    }

    private async void TreeFilterSearch_Click(object? sender, RoutedEventArgs e)
    {
        await RunTreeFilterSearchAsync();
    }

    /// <summary>深度搜索当前活动连接的元数据（复用元数据搜索窗口，结果可定位回树）。</summary>
    private async Task RunTreeFilterSearchAsync()
    {
        if (_services is null || DataContext is not MainWindowViewModel vm)
            return;

        var keyword = TreeFilterBox.Text?.Trim();
        if (string.IsNullOrEmpty(keyword))
        {
            return;
        }

        // 应用内 URI 直达：dbm://<连接>/<数据库>/[schema/]<类型>/<对象名>。
        if (keyword.StartsWith(DatabaseManager.AppCore.Common.DbObjectUri.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            await LocateDbmUriAsync(keyword);
            return;
        }

        // 元数据搜索按连接名按需连接，因此下拉框收录全部已保存连接（活动连接排前），
        // 避免尚未连接任何连接时下拉框为空、无法搜索。
        var searchableNames = GetSearchableConnectionNames(vm);
        if (searchableNames.Count == 0)
        {
            vm.QueryEditor.StatusMessage = "请先在对象浏览器中连接一个连接，再搜索对象。";
            return;
        }

        var preferred = vm.SelectedQueryTab?.ConnectionName;
        var searchVm = _services.GetRequiredService<SearchViewModel>();
        searchVm.SetConnections(
            searchableNames,
            !string.IsNullOrEmpty(preferred) && searchableNames.Contains(preferred) ? preferred : searchableNames[0]);
        searchVm.Keyword = keyword;

        var window = new SearchWindow(searchVm);
        searchVm.SearchCommand.Execute(null); // 打开即搜索
        await window.ShowDialog<object?>(this);

        await HandleSearchResultAsync(window, vm);
    }

    private void RunningTasks_Click(object? sender, RoutedEventArgs e)
    {
        OpenTaskCenter();
    }

    /// <summary>解析应用内 dbm:// URI 并定位到对象树节点（复用搜索结果的定位逻辑；失败时给出明确提示）。</summary>
    private async Task LocateDbmUriAsync(string uri)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (!DatabaseManager.AppCore.Common.DbObjectUri.TryParse(uri, out var target, out var error) || target is null)
        {
            SetQueryStatus($"URI 解析失败：{error}");
            return;
        }

        var item = new SearchResultItem
        {
            Kind = target.Kind,
            ConnectionName = target.ConnectionName,
            DatabaseName = target.DatabaseName,
            Schema = target.Schema,
            Name = target.ObjectName,
        };

        var node = await LocateNodeInTreeAsync(item);
        if (node is null)
        {
            // LocateNodeInTreeAsync 已按缺失层级写入具体提示，这里补充 URI 上下文。
            SetQueryStatus($"未能直达「{uri}」：对象树中未找到对应节点（连接需已展开加载）。");
        }
    }

    private void OpenTaskCenter()
    {
        if (_services is null)
        {
            return;
        }

        var vm = _services.GetRequiredService<TaskCenterViewModel>();
        new TaskCenterWindow(vm).Show(this); // 非模态：任务运行时可随时查看
    }

    /// <summary>恢复窗口布局：大小/位置/最大化状态与左栏宽度（位置钳制到可见屏幕，多显示器安全）。</summary>
    private void RestoreWindowLayout()
    {
        var settings = _services?.GetService<IAppSettingsService>();
        _layoutHelper = new WindowLayoutHelper(this, MainContentGrid, settings)
        {
            MenuPanel = MainMenuPanel,
            ToolbarPanel = MainToolbarPanel,
            StatusBarPanel = MainStatusBarPanel,
            Splitter = MainSplitter,
            ExplorerPanel = ObjectsExplorerPanel,
        };

        _layoutHelper.Restore();
        _restoreMaximizedAfterFirstRender = _layoutHelper.ShouldRestoreMaximized();

        // 恢复专注模式状态（不再次持久化）。
        if (settings is not null && DataContext is MainWindowViewModel focusVm)
        {
            focusVm.FocusMode = settings.Settings.Workspace.FocusMode;
            _layoutHelper.ApplyFocusMode(settings.Settings.Workspace.FocusMode);
        }
    }

    /// <summary>视图菜单：切换专注模式。</summary>
    private void MenuFocusMode_Click(object? sender, RoutedEventArgs e) => ToggleFocusMode();

    /// <summary>切换专注模式：折叠菜单/工具栏/状态栏与对象浏览器，仅保留查询编辑区（F11）。</summary>
    private void ToggleFocusMode()
    {
        if (DataContext is not MainWindowViewModel vm || _layoutHelper is null)
        {
            return;
        }

        vm.FocusMode = !vm.FocusMode;
        _layoutHelper.ApplyFocusMode(vm.FocusMode);
        _layoutHelper.PersistFocusMode(vm.FocusMode);
    }

    /// <summary>保存窗口布局与左栏宽度。</summary>
    private void SaveWindowLayout() => _layoutHelper?.Save();

    /// <summary>窗口真实关闭后：捕获查询标签会话（SQL 草稿）与窗口布局。</summary>
    protected override void OnClosed(EventArgs e)
    {
        _scheduleTimer?.Stop();
        _treeFilterDebounceTimer?.Stop();
        _connectionLoading.Cancel();
        _connectionLoading.Dispose();
        try
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.CaptureSession();
            }

            SaveWindowLayout();

            if (_taskCenter is not null)
            {
                _taskCenter.TaskFinished -= TaskCenter_TaskFinished;
                _taskCenter.RunsChanged -= TaskCenter_RunsChanged;
            }

            if (_platformSettings is not null)
            {
                _platformSettings.ColorValuesChanged -= PlatformSettings_ColorValuesChanged;
            }
        }
        finally
        {
            base.OnClosed(e);
        }
    }

    /// <summary>SelectedQueryTab 属性变化时切换 DataGrid 列监听目标。</summary>
    private void MainWindow_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.SelectedQueryTab))
        {
            RefreshQueryTabColumnListener();
        }
    }

    /// <summary>
    /// 主窗口关闭前处理后台任务和未保存的结果网格修改。
    /// </summary>
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (e.Cancel || _closingConfirmed || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var taskCenter = _taskCenter ?? _services?.GetService<ITaskCenterService>();
        if (_closingCheckInProgress)
        {
            e.Cancel = true;
            return;
        }
        if (taskCenter?.HasRunning != true && !vm.QueryTabs.Any(t => t.HasPendingChanges || t.IsModified || t.IsSavingChanges || t.IsExecuting))
        {
            foreach (var tab in vm.QueryTabs) tab.MarkClosed();
            return;
        }

        e.Cancel = true;
        _closingCheckInProgress = true;
        _scheduleTimer?.Stop();
        try
        {
            if (taskCenter is { HasRunning: true } && !await ConfirmTasksStoppedAsync(taskCenter)) return;
            if (!await ConfirmPendingEditsAsync(vm)) return;
            if (taskCenter is { HasRunning: true } && !await ConfirmTasksStoppedAsync(taskCenter)) return;

            if (vm.QueryTabs.Any(t => t.IsExecuting) && !await ConfirmDialog.ShowAsync(this,
                "仍有查询正在运行", "退出会请求取消运行中的查询。已经提交的数据库修改不会撤销。是否退出？")) return;
            foreach (var tab in vm.QueryTabs) tab.MarkClosed();
            _closingConfirmed = true;
            Close();
        }
        catch (Exception ex)
        {
            AppExceptionHandler.Report(ex, "退出数据库管理器");
        }
        finally
        {
            _closingCheckInProgress = false;
            if (!_closingConfirmed) _scheduleTimer?.Start();
        }
    }

    private async Task<bool> ConfirmTasksStoppedAsync(ITaskCenterService taskCenter)
    {
        if (!await ConfirmDialog.ShowAsync(
            this,
            "后台任务正在运行",
            $"有 {taskCenter.RunningCount} 个后台任务正在运行。是否取消这些任务并继续检查退出条件？"))
            return false;

        foreach (var run in taskCenter.Runs.Where(r => r.State == TaskRunState.Running).ToList())
            taskCenter.Cancel(run.Id);
        for (int i = 0; i < 30 && taskCenter.HasRunning; i++)
            await Task.Delay(100);
        if (!taskCenter.HasRunning) return true;

        await MessageBox.ShowAsync(this,
            "部分任务还在停止或清理。请在任务中心查看进度，等任务结束后再退出。",
            "正在取消后台任务", MessageBoxIcon.Warning, MessageBoxButton.OK);
        return false;
    }

    private async Task<bool> ConfirmPendingEditsAsync(MainWindowViewModel vm)
    {
        if (vm.QueryTabs.Any(t => t.IsSavingChanges))
        {
            await MessageBox.ShowAsync(this,
                "请等待结果集修改保存完成，再退出应用。",
                "正在保存数据", MessageBoxIcon.Warning, MessageBoxButton.OK);
            return false;
        }
        var dataChangedTabs = vm.QueryTabs.Where(t => t.HasPendingChanges).ToList();
        var modifiedTabs = vm.QueryTabs.Where(t => t.IsModified).ToList();

        if (dataChangedTabs.Count == 0 && modifiedTabs.Count == 0)
            return true;

        var messageParts = new List<string>();
        if (dataChangedTabs.Count > 0)
        {
            messageParts.Add($"{dataChangedTabs.Count} 个标签的结果集有未保存的数据修改");
        }
        if (modifiedTabs.Count > 0)
        {
            messageParts.Add($"{modifiedTabs.Count} 个标签的 SQL 文本尚未保存到文件");
        }

        var result = await ConfirmDialog.ShowWithCancelAsync(
            this,
            "未保存的更改",
            $"有 {string.Join("，", messageParts)}。SQL 草稿会随工作区恢复。\n\n「是」保存数据修改并退出；「否」放弃数据修改并退出；「取消」留在应用。");

        if (result is null) return false;

        if (result == true)
        {
            // 逐个保存数据修改；任一保存失败（含用户取消）则留在应用。
            foreach (var tab in dataChangedTabs)
            {
                await tab.SaveEditsAsync();
                if (tab.HasPendingChanges) return false;
            }
        }

        return true;
    }

    /// <summary>主窗口关闭确认已通过（避免二次弹窗）。</summary>
    private bool _closingConfirmed;
    private bool _closingCheckInProgress;

    /// <summary>保存刷新后在结果网格中滚动并选中指定行。</summary>
    private void LocateRowInResultGrid(QueryResultRow row)
    {
        if (FindDataGridInVisualTree(this) is { } grid)
        {
            grid.ScrollIntoView(row, null);
            grid.SelectedItem = row;
        }
    }

    /// <summary>当前查询标签的可编辑状态变化时，重建结果网格列（只读/可编辑切换）。</summary>
    private void CurrentQueryTab_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_currentQueryTab is null) return;

        if (e.PropertyName is nameof(QueryTabViewModel.IsResultEditable)
            or nameof(QueryTabViewModel.HasResult))
        {
            ScheduleResultGridColumnsRebuild();
        }
    }

    /// <summary>对象树选中变化时更新当前数据库/Schema 上下文（供 Schema 选择器展示）。</summary>
    private void ObjectsTree_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (ObjectsTree.SelectedItem is DbObjectTreeNode node)
        {
            // 无论选中连接本身还是它的任意子节点，都同步所属连接和数据库 / Schema 上下文。
            // 元数据搜索等操作因此始终作用于用户当前浏览的对象，而不是上一次选中的连接。
            var connectionNode = node.NodeType == DbObjectTreeNodeType.Connection
                ? node
                : FindConnectionNode(node);
            if (connectionNode?.Connection is not null &&
                !string.Equals(vm.SelectedConnection?.Name, connectionNode.Connection.Name, StringComparison.Ordinal))
            {
                vm.SelectedConnection = connectionNode.Connection;
            }

            // 更新当前数据库/Schema 上下文
            if (node.NodeType == DbObjectTreeNodeType.Database)
            {
                vm.CurrentDatabase = node.Name;
                vm.CurrentSchema = string.Empty;
                vm.SchemaSelectorVisible = false;
            }
            else if (node.NodeType == DbObjectTreeNodeType.Schema)
            {
                vm.CurrentDatabase = node.DatabaseName ?? vm.CurrentDatabase;
                vm.CurrentSchema = node.Name;
                vm.SchemaSelectorVisible = true;
            }
        }
    }

    /// <summary>对象树节点展开时按需懒加载子级。</summary>
    private async void ObjectsTree_Item_Expanded(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        // 就地过滤计算期间不触发懒加载；用户手动展开时 IsFiltering 为 false。
        if (vm.ObjectsExplorer.IsFiltering)
            return;

        if (e.Source is not TreeViewItem item || item.DataContext is not DbObjectTreeNode node)
            return;

        // 过滤激活时把用户新展开的分支纳入当前筛选范围；过滤本身不会自动展开或加载子级。
        vm.ObjectsExplorer.NotifyNodeExpanded(node);

        // 连接节点展开：若尚未连接或对象树已被卸载则自动建立连接并加载对象树。
        if (node.NodeType == DbObjectTreeNodeType.Connection)
        {
            if (!node.IsConnectionActive || node.Children.Count == 0)
            {
                await vm.ConnectConnectionNodeAsync(node);
                NotifySqlEditorsObjectTreeChanged(node);
            }
            return;
        }

        // 找到所属连接节点，以确定使用的连接。
        var connectionNode = FindConnectionNode(node);
        if (connectionNode is null || connectionNode.Connection is null)
            return;
        string connectionName = connectionNode.Name;

        switch (node.NodeType)
        {
            case DbObjectTreeNodeType.Database:
                await vm.ObjectsExplorer.LoadDatabaseChildrenAsync(node, connectionName);
                break;
            case DbObjectTreeNodeType.Folder:
                await vm.ObjectsExplorer.LoadFolderChildrenAsync(node, connectionName);
                break;
            case DbObjectTreeNodeType.PrincipalFolder:
                await vm.ObjectsExplorer.LoadPrincipalFolderAsync(node);
                return;
            case DbObjectTreeNodeType.CatalogFolder:
                await vm.ObjectsExplorer.LoadCatalogFolderAsync(node);
                return;
            case DbObjectTreeNodeType.ChildFolder:
                await vm.ObjectsExplorer.LoadTableChildFolderAsync(node, connectionName);
                break;
        }

        // 任意节点展开后通知所有打开的 SQL 编辑器重建对象名缓存，
        // 让 DbObjectColorizingTransformer 立刻把新加载的表/视图/列高亮。
        NotifySqlEditorsObjectTreeChanged(connectionNode);
    }

    /// <summary>对象树节点折叠时刷新过滤范围，将已折叠的分支移出当前筛选。</summary>
    private void ObjectsTree_Item_Collapsed(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;
        if (vm.ObjectsExplorer.IsFiltering)
            return;
        if (e.Source is not TreeViewItem item || item.DataContext is not DbObjectTreeNode node)
            return;

        vm.ObjectsExplorer.NotifyNodeCollapsed(node);
    }

    private void NotifySqlEditorsObjectTreeChanged(DbObjectTreeNode connectionNode)
    {
        // 只刷新使用该连接的编辑器，并让它们共享一次对象树遍历结果，
        // 避免多标签页大对象树下的 O(编辑器数 × 节点数) 重复遍历。
        string? connectionName = connectionNode.Name;
        if (string.IsNullOrWhiteSpace(connectionName)) return;

        var editors = new List<Controls.SqlEditor>();
        foreach (var editor in Controls.SqlEditor.LiveInstances)
        {
            if (string.Equals(editor.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))
                editors.Add(editor);
        }
        if (editors.Count == 0) return;

        var snapshot = Controls.SqlEditor.BuildLoadedObjectSnapshot(connectionNode);
        foreach (var editor in editors)
        {
            editor.NotifyObjectTreeChanged(connectionName, snapshot);
        }
    }

    /// <summary>向上查找节点所属的连接根节点。</summary>
    private static DbObjectTreeNode? FindConnectionNode(DbObjectTreeNode node)
    {
        var current = node.Parent;
        while (current is not null)
        {
            if (current.NodeType == DbObjectTreeNodeType.Connection)
                return current;
            current = current.Parent;
        }
        return null;
    }

    private async void MenuNewConnection_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || DataContext is not MainWindowViewModel)
            return;

        var connVm = _services.GetRequiredService<ConnectionManagerViewModel>();
        var dialog = new ConnectWindow(connVm) { DataContext = connVm };
        await dialog.ShowDialog<object?>(this);

        if (IsVisible && DataContext is MainWindowViewModel vm)
            await vm.RefreshConnectionsAsync(_connectionLoading.Token);
    }

    private async void MenuConnectionManager_Click(object? sender, RoutedEventArgs e)
        => await OpenConnectionManagerAsync();

    /// <summary>打开连接管理窗口，关闭后刷新连接列表。</summary>
    private async Task OpenConnectionManagerAsync()
    {
        if (_services is null)
            return;

        var connVm = _services.GetRequiredService<ConnectionManagerViewModel>();
        var window = new ConnectionManagerWindow(connVm)
        {
            GetSaveBlockReason = DataContext is MainWindowViewModel workspace ? workspace.GetConnectionEditBlockReason : null,
        };
        await window.ShowDialog<object?>(this);

        if (IsVisible && DataContext is MainWindowViewModel vm)
            await vm.RefreshConnectionsAsync(_connectionLoading.Token);
    }

    /// <summary>打开全库数据搜索窗口（跨表搜索数据内容）。</summary>
    private void MenuFullDataSearch_Click(object? sender, RoutedEventArgs e)
    {        if (_services is null)
            return;

        var searchService = _services.GetRequiredService<IFullDataSearchService>();
        var connectionService = _services.GetRequiredService<IDbConnectionService>();

        var window = new FullDataSearchWindow(
            searchService,
            connectionService,
            (connectionName, databaseName, sql) => OpenSqlInNewTab(connectionName, sql, databaseName));
        window.Show(this);
    }

    /// <summary>打开会话与锁监控窗口。</summary>
    private void MenuSessionMonitor_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var window = new SessionMonitorWindow(
            _services.GetRequiredService<IDbSessionService>(),
            _services.GetRequiredService<IDbConnectionService>());
        window.Show(this);
    }

    /// <summary>打开统一设置窗口；保存后重新应用外观与缩放，并同步删除确认开关。</summary>
    private async void MenuSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (_appSettings is null)
            return;

        var window = new SettingsWindow(_appSettings);
        await window.ShowDialog(this);
        if (!window.Saved)
            return;

        ApplyThemeMode(_appSettings.Settings.ThemeMode);
        ApplyFontScale(_appSettings.Settings.FontScale);

        if (DataContext is MainWindowViewModel vm
            && vm.RequireDeleteNameConfirmation != _appSettings.Settings.RequireDeleteNameConfirmation)
        {
            vm.RequireDeleteNameConfirmation = _appSettings.Settings.RequireDeleteNameConfirmation;
        }
    }

    private UserManagementWindow? _userManagementWindow;

    /// <summary>打开用户与权限管理窗口。</summary>
    private void MenuUserManagement_Click(object? sender, RoutedEventArgs e)
        => AppExceptionHandler.Run(OpenUserManagementAsync, "用户与角色管理");

    private async Task OpenUserManagementAsync()
    {
        if (_services is null)
            return;

        var window = new UserManagementWindow(
            _services.GetRequiredService<IDbUserService>(),
            _services.GetRequiredService<IDbConnectionService>());
        window.Show(this);
        await window.LoadConnectionsAsync();
    }

    /// <summary>从对象树打开管理窗口，并按数据库和安全主体预填上下文。</summary>
    private async Task OpenUserManagementForNodeAsync(DbObjectTreeNode node, PrincipalManagementAction action)
    {
        if (_services is null || DataContext is not MainWindowViewModel vm)
            return;

        var connection = node.FindConnectionNode()?.Connection;
        if (connection is null)
            return;
        var databaseName = vm.GetPrincipalManagementDatabase(node);

        if (_userManagementWindow is null || !_userManagementWindow.IsVisible)
        {
            _userManagementWindow = new UserManagementWindow(
                _services.GetRequiredService<IDbUserService>(),
                _services.GetRequiredService<IDbConnectionService>());
            _userManagementWindow.Show(this);
        }
        else
        {
            _userManagementWindow.Activate();
        }

        var window = _userManagementWindow;

        await window.OpenPrincipalAsync(connection, node, action, databaseName);
    }

    /// <summary>打开查询性能剖析窗口（预填当前查询标签的连接与 SQL）。</summary>
    private void MenuQueryProfiler_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var window = new QueryProfilerWindow(
            _services.GetRequiredService<IQueryProfilerService>(),
            _services.GetRequiredService<IDbConnectionService>());

        var tab = _currentQueryTab;
        if (tab is not null)
        {
            window.SetContext(tab.ConnectionName, tab.SqlText);
        }

        window.Show(this);
    }

    /// <summary>打开仪表盘窗口。</summary>
    private void MenuDashboard_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var window = new DashboardWindow(
            _services.GetRequiredService<IDashboardService>(),
            _services.GetRequiredService<IQueryService>(),
            _services.GetRequiredService<IDbConnectionService>());
        window.Show(this);
    }

    /// <summary>打开任务定时调度窗口。</summary>
    private void MenuSchedule_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var window = new ScheduleWindow(
            _services.GetRequiredService<IScheduleService>(),
            _services.GetRequiredService<IDbConnectionService>());
        window.Show(this);
    }

    /// <summary>把当前查询结果绘制为图表。</summary>
    private void ToolChartResults_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _currentQueryTab is null)
            return;

        var window = new ChartWindow(_currentQueryTab, _services.GetService<IDashboardService>());
        window.Show(this);
    }

    /// <summary>浮动结果窗口表（按标签页 Id）。</summary>
    private readonly Dictionary<int, FloatingResultWindow> _floatingResults = new();

    /// <summary>把当前查询标签的结果区浮动为独立窗口。</summary>
    private void ToolFloatResult_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentQueryTab is null)
            return;

        if (_floatingResults.TryGetValue(_currentQueryTab.TabId, out var existing))
        {
            existing.Activate();
            return;
        }

        var tab = _currentQueryTab;
        tab.IsResultFloating = true;

        var window = new FloatingResultWindow(tab, () =>
        {
            tab.IsResultFloating = false;
            _floatingResults.Remove(tab.TabId);
        });

        window.Show(this);
        _floatingResults[tab.TabId] = window;
    }

    /// <summary>在新查询标签中打开 SQL（供工具窗口回调）。</summary>
    private void OpenSqlInNewTab(string connectionName, string sql, string? databaseName = null)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.OpenSqlInNewTab(connectionName, sql, databaseName);
        }
    }

    /// <summary>打开元数据搜索窗口（P0：DB Metadata Search / Open Database Object）。</summary>
    private async void MenuSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || DataContext is not MainWindowViewModel vm)
            return;

        // 获取当前选中的连接（优先：对象树当前选中节点所属连接 → SelectedConnection → 最后连接的连接）。
        // 搜索范围默认限定为当前选中的连接与其当前数据库。
        var activeConnectionName = ResolveActiveConnectionForSearch(vm);

        // 始终弹出搜索窗口。下拉框收录全部已保存连接（活动连接排前），
        // 搜索服务按连接名按需连接，未连接也能直接搜索，避免下拉框为空无法使用。
        var searchVm = _services.GetRequiredService<SearchViewModel>();

        var searchableNames = GetSearchableConnectionNames(vm);
        if (searchableNames.Count == 0)
        {
            searchVm.SetConnections(Array.Empty<string>(), string.Empty);
            searchVm.StatusMessage = "尚未保存任何连接。请先新建连接，再使用元数据搜索。";
        }
        else
        {
            var defaultName = !string.IsNullOrEmpty(activeConnectionName) && searchableNames.Contains(activeConnectionName)
                ? activeConnectionName
                : searchableNames[0];

            // CurrentDatabase/Schema belong to the browser's selected connection. A tab on
            // another connection must only contribute its own database, never that schema.
            var browserScope = string.Equals(defaultName, vm.SelectedConnection?.Name, StringComparison.Ordinal);
            var database = browserScope ? vm.CurrentDatabase :
                defaultName == vm.SelectedQueryTab?.ConnectionName ? vm.SelectedQueryTab.DatabaseName : null;
            var schema = browserScope ? vm.CurrentSchema : null;
            searchVm.SetConnections(searchableNames, defaultName, database, schema);
            searchVm.StatusMessage = string.IsNullOrEmpty(database)
                ? $"将在连接「{defaultName}」下搜索..."
                : string.IsNullOrEmpty(schema)
                    ? $"将在连接「{defaultName}」的数据库「{database}」下搜索..."
                    : $"将在连接「{defaultName}」的数据库「{database}」和 Schema「{schema}」下搜索...";
        }

        var window = new SearchWindow(searchVm);
        await window.ShowDialog<object?>(this);

        await HandleSearchResultAsync(window, vm);
    }

    private async Task HandleSearchResultAsync(SearchWindow window, MainWindowViewModel vm)
    {
        if (window.SelectedItemResult is not { } result) return;
        if (window.GenerateSelectRequested)
            vm.OpenSearchSelectDraft(result);
        else
        {
            // The inline filter hides unloaded branches, including the requested destination.
            if (!string.IsNullOrWhiteSpace(TreeFilterBox.Text)) TreeFilterBox.Text = string.Empty;
            StopTreeFilterDebounce();
            vm.ObjectsExplorer.ClearTreeFilter();
            await LocateNodeInTreeAsync(result);
        }
    }

    /// <summary>
    /// 解析用于元数据搜索的当前活动连接名称。
    /// 优先级：对象树当前选中节点所属连接 → SelectedConnection → 任意活动连接 → null。
    /// </summary>
    /// <summary>
    /// 对象树中全部连接名（去重，活动连接排在前面）。元数据搜索服务按连接名按需连接，
    /// 因此搜索范围可以包含未连接的已保存连接，避免下拉框为空。
    /// </summary>
    private static List<string> GetSearchableConnectionNames(MainWindowViewModel vm)
    {
        return vm.ObjectsExplorer.RootNodes
            .Where(n => n.NodeType == DbObjectTreeNodeType.Connection && !string.IsNullOrEmpty(n.Name))
            .OrderByDescending(n => n.IsConnectionActive)
            .Select(n => n.Name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string? ResolveActiveConnectionForSearch(MainWindowViewModel vm)
    {
        // 1) 对象树当前选中节点所属的连接（前提是已活动）。
        var selectedTreeConnection = ObjectsTree.SelectedItem is DbObjectTreeNode selectedTreeNode
            ? FindConnectionNode(selectedTreeNode)
            : null;
        if (selectedTreeConnection?.IsConnectionActive == true)
        {
            return selectedTreeConnection.Name;
        }

        // 2) 当前查询标签使用的连接（若来自已活动连接）。
        var queryTabConn = vm.SelectedQueryTab?.ConnectionName;
        if (!string.IsNullOrEmpty(queryTabConn) && vm.ObjectsExplorer.IsConnected(queryTabConn))
        {
            return queryTabConn;
        }

        // 3) 主窗口当前选中的连接（若已活动）。
        if (vm.SelectedConnection?.Name is { } selName && vm.ObjectsExplorer.IsConnected(selName))
        {
            return selName;
        }

        // 4) 退回任意一个活动连接。
        return vm.ObjectsExplorer.RootNodes
            .FirstOrDefault(n => n.NodeType == DbObjectTreeNodeType.Connection && n.IsConnectionActive)
            ?.Name;
    }

    /// <summary>
    /// 在对象树中定位搜索结果对应的节点：逐级展开（触发懒加载）并选中目标。
    /// 返回定位到的节点；失败时返回 null 并给出状态提示。
    /// </summary>
    private async Task<DbObjectTreeNode?> LocateNodeInTreeAsync(SearchResultItem item)
    {
        if (DataContext is not MainWindowViewModel vm)
            return null;

        var connectionNode = vm.ObjectsExplorer.FindConnectionNode(item.ConnectionName);
        if (connectionNode is null || !connectionNode.IsConnectionActive)
        {
            SetQueryStatus($"连接「{item.ConnectionName}」未激活，无法定位。");
            return null;
        }

        if (!item.MatchesProfile(connectionNode.Connection))
        {
            SetQueryStatus("搜索结果的连接配置已更改，请重新搜索。");
            return null;
        }
        await ExpandContainerAsync(connectionNode);

        // 数据库节点
        var dbNode = connectionNode.Children.FirstOrDefault(c =>
            c.NodeType == DbObjectTreeNodeType.Database &&
            string.Equals(c.Name, item.DatabaseName, StringComparison.Ordinal));

        if (dbNode is null)
        {
            SetQueryStatus($"未在对象树中找到数据库「{item.DatabaseName}」。");
            return null;
        }

        try
        {
            await vm.ObjectsExplorer.LoadDatabaseChildrenAsync(dbNode, connectionNode.Name);
        }
        catch (Exception ex)
        {
            SetQueryStatus($"无法加载数据库「{item.DatabaseName}」：{ex.Message}");
            return null;
        }
        await ExpandContainerAsync(dbNode);

        // 多 Schema 数据库（Postgres/Kingbase 等）存在 Schema 层；单层结构直接是类型文件夹。
        var schemaParent = dbNode;
        if (!string.IsNullOrEmpty(item.Schema))
        {
            var schemaNode = dbNode.Children.FirstOrDefault(c =>
                c.NodeType == DbObjectTreeNodeType.Schema &&
                string.Equals(c.Name, item.Schema, StringComparison.Ordinal));

            if (schemaNode is not null)
            {
                await ExpandContainerAsync(schemaNode);
                schemaParent = schemaNode;
            }
            else if (dbNode.Children.Any(n => n.NodeType == DbObjectTreeNodeType.Schema))
            {
                SetQueryStatus($"未在数据库「{item.DatabaseName}」中找到 Schema「{item.Schema}」。");
                return null;
            }
        }

        // 类型文件夹（Tables / Views / Procedures / Functions / Sequences）
        var folderName = item.Kind switch
        {
            SearchObjectKind.Table => "Tables",
            SearchObjectKind.View => "Views",
            SearchObjectKind.Procedure => "Procedures",
            SearchObjectKind.Function => "Functions",
            SearchObjectKind.Sequence => "Sequences",
            _ => "Tables",
        };

        var folderNode = schemaParent.Children.FirstOrDefault(c =>
            c.NodeType == DbObjectTreeNodeType.Folder &&
            string.Equals(c.Name, folderName, StringComparison.OrdinalIgnoreCase));

        if (folderNode is null)
        {
            SetQueryStatus($"未找到类型文件夹「{folderName}」。");
            return null;
        }

        // 懒加载文件夹内容（已加载时内部会跳过）。
        try
        {
            await vm.ObjectsExplorer.LoadFolderChildrenAsync(folderNode, connectionNode.Name);
        }
        catch
        {
            // 加载失败时继续尝试用现有子节点匹配。
        }

        await ExpandContainerAsync(folderNode);

        var objectNode = item.FindRelationOrObject(folderNode.Children);

        if (objectNode is null)
        {
            SetQueryStatus($"未在对象树中找到「{item.DisplayText}」。");
            return null;
        }

        var target = objectNode;

        // 列结果：继续深入 Columns 子文件夹定位列子节点。
        if (item.Kind == SearchObjectKind.Column)
        {
            await ExpandContainerAsync(objectNode);
            var columnsFolder = objectNode.Children.FirstOrDefault(c =>
                c.NodeType == DbObjectTreeNodeType.ChildFolder &&
                string.Equals(c.Name, "Columns", StringComparison.OrdinalIgnoreCase));

            target = null;
            if (columnsFolder is not null)
            {
                try
                {
                    await vm.ObjectsExplorer.LoadTableChildFolderAsync(columnsFolder, connectionNode.Name);
                }
                catch
                {
                    // 忽略加载失败。
                }

                await ExpandContainerAsync(columnsFolder);

                target = columnsFolder.Children.FirstOrDefault(c =>
                    c.NodeType == DbObjectTreeNodeType.ChildObject &&
                    string.Equals(c.Name, item.Name, StringComparison.Ordinal));
            }
        }

        if (target is null || !connectionNode.IsConnectionActive || !item.MatchesProfile(connectionNode.Connection) ||
            !ReferenceEquals(vm.ObjectsExplorer.FindConnectionNode(item.ConnectionName), connectionNode) ||
            !IsCurrentTreePath(target, connectionNode))
        {
            SetQueryStatus($"「{item.DisplayText}」已不存在或对象树已刷新，未定位。");
            return null;
        }

        ObjectsTree.SelectedItem = target;

        if (ObjectsTree.ContainerFromItem(target) is TreeViewItem targetContainer)
        {
            targetContainer.BringIntoView();
        }

        // 搜索高亮：短暂高亮目标节点，2秒后自动清除
        target.IsHighlighted = true;
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() => target.IsHighlighted = false);
        });

        return target;
    }

    private static bool IsCurrentTreePath(DbObjectTreeNode target, DbObjectTreeNode root)
    {
        for (var node = target; !ReferenceEquals(node, root); node = node.Parent)
            if (node.Parent is null || !node.Parent.Children.Contains(node)) return false;
        return true;
    }

    /// <summary>等待 TreeViewItem 容器生成并展开（容器可能因虚拟化延迟出现，轮询等待）。</summary>
    private async Task<TreeViewItem?> ExpandContainerAsync(DbObjectTreeNode node)
    {
        TreeViewItem? container = null;

        for (var attempt = 0; attempt < 30; attempt++)
        {
            container = ObjectsTree.ContainerFromItem(node) as TreeViewItem;

            if (container is not null)
            {
                container.IsExpanded = true;
                break;
            }

            await Task.Delay(20);
        }

        return container;
    }

    /// <summary>向当前查询标签写入状态提示。</summary>
    private void SetQueryStatus(string message)
    {
        if (DataContext is MainWindowViewModel vm && vm.SelectedQueryTab is not null)
        {
            vm.SelectedQueryTab.StatusMessage = message;
        }
    }

    /// <summary>打开数据库转换窗口（阶段 4）。</summary>
    private async void MenuConvert_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var convertVm = _services.GetRequiredService<ConvertViewModel>();
        var window = new ConvertWindow(convertVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开结构对比窗口（阶段 4）。</summary>
    private async void MenuSchemaCompare_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var compareVm = _services.GetRequiredService<SchemaCompareViewModel>();
        var window = new SchemaCompareWindow(compareVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开数据对比窗口（阶段 4）。</summary>
    private async void MenuDataCompare_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var dataCompareVm = _services.GetRequiredService<DataCompareViewModel>();
        var window = new DataCompareWindow(dataCompareVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开数据库诊断窗口（阶段 4）。</summary>
    private async void MenuDiagnose_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var diagnoseVm = _services.GetRequiredService<DiagnoseViewModel>();
        var window = new DiagnoseWindow(diagnoseVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开数据库优化窗口（阶段 4）。</summary>
    private async void MenuOptimize_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var optimizeVm = _services.GetRequiredService<OptimizeViewModel>();
        var window = new OptimizeWindow(optimizeVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开依赖分析窗口（阶段 4）。</summary>
    private async void MenuDependency_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var dependencyVm = _services.GetRequiredService<DependencyViewModel>();
        var window = new DependencyWindow(dependencyVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开统计窗口（阶段 5）。</summary>
    private async void MenuStatistic_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var statisticVm = _services.GetRequiredService<StatisticViewModel>();
        var window = new StatisticWindow(statisticVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开索引碎片分析窗口（阶段 5）。</summary>
    private async void MenuIndexFragmentation_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var fragVm = _services.GetRequiredService<IndexFragmentationViewModel>();
        var window = new IndexFragmentationWindow(fragVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开数据库备份窗口（阶段 5）。</summary>
    private async void MenuBackup_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var backupVm = _services.GetRequiredService<BackupViewModel>();
        var window = new BackupWindow(backupVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开代码生成窗口（阶段 5）。</summary>
    private async void MenuCodeGenerate_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var codeGenVm = _services.GetRequiredService<CodeGenerateViewModel>();
        var window = new CodeGenerateWindow(codeGenVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开文档生成窗口（阶段 5）。</summary>
    private async void MenuColumnDocumentation_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var docVm = _services.GetRequiredService<ColumnDocumentationViewModel>();
        var window = new ColumnDocumentationWindow(docVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开数据导出窗口（阶段 6 / M6）。</summary>
    private async void MenuExport_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var exportVm = _services.GetRequiredService<ExportViewModel>();
        var window = new ExportWindow(exportVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开数据导入窗口（阶段 6 / M6）。</summary>
    private async void MenuImport_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var importVm = _services.GetRequiredService<ImportViewModel>();
        var window = new ImportWindow(importVm);
        await window.ShowDialog<object?>(this);
    }

    private void MenuP2Workbench_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null || DataContext is not MainWindowViewModel vm) return;
        var tab = vm.SelectedQueryTab;
        var snapshot = tab?.SelectedResultSnapshot?.Result;
        int page = int.TryParse((sender as Control)?.Tag?.ToString(), out var selectedPage) ? selectedPage : 0;
        Window window = page switch
        {
            1 => new TestDataWindow(_services, tab?.ConnectionName, tab?.DatabaseName),
            2 => new QualityWindow(_services, tab?.ConnectionName, tab?.DatabaseName),
            3 => new DictionaryWindow(_services, tab?.ConnectionName, tab?.DatabaseName),
            4 => new AiSqlWindow(_services, tab?.ConnectionName, tab?.DatabaseName),
            5 => new ConnectionTransferWindow(_services, tab?.ConnectionName, tab?.DatabaseName),
            6 => new ExternalImportWindow(_services, tab?.ConnectionName, tab?.DatabaseName),
            7 => new MaskWindow(_services, tab?.ConnectionName, tab?.DatabaseName, snapshot),
            _ => new QueryBuilderWindow(_services, (c, sql) => vm.OpenSqlInNewTab(c.Name, sql, c.Database), tab?.ConnectionName, tab?.DatabaseName)
        };
        window.Show(this);
    }

    /// <summary>打开 JSON 查看器（工具菜单）。</summary>
    private async void MenuJsonViewer_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
            return;

        var jsonVm = _services.GetRequiredService<JsonViewerViewModel>();
        var window = new JsonViewerWindow(jsonVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>显示「关于」对话框。</summary>
    private async void MenuAbout_Click(object? sender, RoutedEventArgs e)
    {
        var title = "关于 DatabaseManager";
        var version = typeof(Program).Assembly.GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "1.3.0";
        var msg =
@"DatabaseManager
跨平台数据库管理与迁移工具
================================
版本: " + version + @"
技术栈: .NET 10 + Avalonia
        主题 Semi.Avalonia / 控件与对话框 Ursa
许可证: MIT License
================================
开源仓库:
https://github.com/liu4113231988/DatabaseManager

主要功能:
- 支持 SQL Server / MySQL / Oracle / PostgreSQL / SQLite / KingbaseES / DuckDB / 达梦(DM8)
- 连接管理 / 对象浏览 / SQL 编辑与执行 / 数据编辑
- 表设计 / 结构对比 / 数据对比 / 数据库转换
- 导入导出 / 备份恢复 / 诊断优化 / 统计

感谢使用！";
        await MessageBox.ShowAsync(this, msg, title, MessageBoxIcon.Information, MessageBoxButton.OK);
    }

    /// <summary>打开脚本文件对话框并加载到查询编辑器。</summary>
    private async void MenuOpenScript_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var storage = StorageProvider;
        var files = await storage.OpenFilePickerAsync(new global::Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "打开 SQL 脚本",
            AllowMultiple = false,
            FileTypeFilter = new[] { new global::Avalonia.Platform.Storage.FilePickerFileType("SQL 脚本") { Patterns = new[] { "*.sql" } } },
        });

        if (files.Count > 0)
        {
            // 打开脚本到当前选中的查询标签页
            if (vm.SelectedQueryTab is not null)
            {
                vm.SelectedQueryTab.SqlText = File.ReadAllText(files[0].Path?.LocalPath ?? string.Empty);
                vm.SelectedQueryTab.StatusMessage = $"已打开 {Path.GetFileName(files[0].Path?.LocalPath)}。";
                vm.TrackRecentScript(files[0].Path?.LocalPath ?? string.Empty);
            }
        }
    }

    /// <summary>保存当前 SQL 到脚本文件。</summary>
    private async void MenuSaveScript_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        var storage = StorageProvider;
        var file = await storage.SaveFilePickerAsync(new global::Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "保存 SQL 脚本",
            SuggestedFileName = "query.sql",
            DefaultExtension = "sql",
            FileTypeChoices = new[] { new global::Avalonia.Platform.Storage.FilePickerFileType("SQL 脚本") { Patterns = new[] { "*.sql" } } },
        });

        if (file is not null)
        {
            // 保存当前标签页 SQL 到文件
            if (vm.SelectedQueryTab is not null)
            {
                File.WriteAllText(file.Path?.LocalPath ?? string.Empty, vm.SelectedQueryTab.SqlText);
                vm.SelectedQueryTab.StatusMessage = $"已保存到 {Path.GetFileName(file.Path?.LocalPath)}。";
            }
        }
    }

    /// <summary>打开最近脚本。</summary>
    private void MenuOpenRecent_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (sender is MenuItem item && item.Tag is string path)
        {
            // 打开最近脚本到当前标签页
            if (vm.SelectedQueryTab is not null && File.Exists(path))
            {
                vm.SelectedQueryTab.SqlText = File.ReadAllText(path);
                vm.SelectedQueryTab.StatusMessage = $"已打开 {Path.GetFileName(path)}。";
                vm.TrackRecentScript(path);
            }
        }
    }

    /// <summary>主工具栏：新建查询。</summary>
    private void ToolNewQuery_Click(object? sender, RoutedEventArgs e)
    {
        (DataContext as MainWindowViewModel)?.NewQuery();
    }

    private void QueryDatabase_DropDownOpened(object? sender, EventArgs e)
    {
        if (sender is Control { DataContext: QueryTabViewModel tab } && DataContext is MainWindowViewModel vm)
            vm.RefreshQueryDatabases(tab);
    }

    private void QueryDatabase_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: QueryTabViewModel tab } selector) return;
        // 等双向绑定完成后恢复被拒绝的选择，避免界面显示与执行上下文不一致。
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(selector.DataContext, tab) && !Equals(selector.SelectedItem, tab.DatabaseName))
                selector.SelectedItem = tab.DatabaseName;
        });
    }

    /// <summary>主工具栏：执行当前查询标签的 SQL（有选区时仅执行选区）。</summary>
    private async void ToolExecute_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.SelectedQueryTab is not null)
        {
            // 若编辑器有选中文本则仅执行选区
            var tabControl = this.FindControl<TabControl>("QueryTabsControl");
            var editor = tabControl is not null ? FindSqlEditorInVisualTree(tabControl) : null;
            var selectedText = editor?.GetSelectedText()?.Trim();
            if (!string.IsNullOrEmpty(selectedText))
            {
                await vm.SelectedQueryTab.ExecuteWithSqlAsync(selectedText);
            }
            else
            {
                await vm.SelectedQueryTab.ExecuteAsync();
            }

            if (vm.SelectedQueryTab.LastErrorLine is > 0 && editor is not null)
                editor.GoToLine(vm.SelectedQueryTab.LastErrorLine.Value);
        }
    }

    #region SQL 编辑器右键菜单 / 快捷键命令

    /// <summary>
    /// SQL 编辑器右键菜单或快捷键抛出的命令。编辑器控件本身没有连接与服务上下文，
    /// 因此交由主窗口按已有流程处理（与工具栏按钮走同一条链路）。
    /// </summary>
    private async void SqlEditor_CommandRequested(object? sender, SqlEditor.SqlEditorCommandEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var editor = sender as SqlEditor;

        switch (e.Kind)
        {
            case SqlEditor.SqlEditorCommandKind.Execute:
                await ExecuteCurrentSqlAsync(vm, e.Sql, editor);
                break;

            case SqlEditor.SqlEditorCommandKind.ExecuteInNewTab:
                await ExecuteSqlInNewTabAsync(vm, e.Sql);
                break;

            case SqlEditor.SqlEditorCommandKind.Explain:
                await ShowExecutionPlanCoreAsync(vm, e.Sql);
                break;

            case SqlEditor.SqlEditorCommandKind.SaveToLibrary:
                SaveSqlToLibrary(e.Sql);
                break;
        }
    }

    /// <summary>执行当前查询标签的 SQL；有选中文本时仅执行选区。</summary>
    private async Task ExecuteCurrentSqlAsync(MainWindowViewModel vm, string? selection, SqlEditor? editor)
    {
        if (vm.SelectedQueryTab is null)
        {
            return;
        }

        var selected = string.IsNullOrWhiteSpace(selection) ? null : selection!.Trim();
        if (!string.IsNullOrEmpty(selected))
        {
            await vm.SelectedQueryTab.ExecuteWithSqlAsync(selected);
        }
        else
        {
            await vm.SelectedQueryTab.ExecuteAsync();
        }

        if (vm.SelectedQueryTab.LastErrorLine is > 0)
        {
            editor?.GoToLine(vm.SelectedQueryTab.LastErrorLine.Value);
        }
    }

    /// <summary>在新标签页执行 SQL（对齐 DBeaver 的 Ctrl+\）。</summary>
    private async Task ExecuteSqlInNewTabAsync(MainWindowViewModel vm, string? selection)
    {
        var sql = string.IsNullOrWhiteSpace(selection) ? vm.SelectedQueryTab?.SqlText : selection;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        var tab = vm.OpenSqlInNewTab(vm.SelectedQueryTab?.ConnectionName ?? vm.SelectedConnection?.Name ?? string.Empty,
            sql!, vm.SelectedQueryTab?.DatabaseName ?? vm.CurrentDatabase);
        await tab.ExecuteAsync();
    }

    /// <summary>把 SQL（选中文本优先）保存为脚本库条目。</summary>
    private void SaveSqlToLibrary(string? selection)
    {
        if (_services is null)
        {
            return;
        }

        var sql = string.IsNullOrWhiteSpace(selection)
            ? (DataContext as MainWindowViewModel)?.SelectedQueryTab?.SqlText
            : selection;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        var libraryVm = _services.GetRequiredService<ScriptLibraryViewModel>();
        libraryVm.InsertToEditorRequested = InsertSqlToCurrentEditor;
        libraryVm.BeginNewWithSql(sql!);
        new ScriptLibraryWindow(libraryVm).ShowDialog(this);
    }

    /// <summary>显示指定 SQL 的执行计划（无连接/无 SQL 时给出提示）。</summary>
    private async Task ShowExecutionPlanCoreAsync(MainWindowViewModel vm, string? selection)
    {
        if (_services is null)
        {
            return;
        }

        var connection = vm.GetSelectedQueryConnection();
        if (connection is null)
        {
            await MessageBox.ShowAsync(this,
                "请先为当前查询标签绑定连接。", "执行计划", MessageBoxIcon.Warning, MessageBoxButton.OK);
            return;
        }

        var sql = string.IsNullOrWhiteSpace(selection) ? vm.SelectedQueryTab?.SqlText : selection;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        var planVm = _services.GetRequiredService<ExecutionPlanViewModel>();
        planVm.Connection = connection;
        planVm.SqlText = sql!;
        await new ExecutionPlanWindow(planVm).ShowDialog(this);
    }

    #endregion

    /// <summary>取消当前正在执行的 SQL。</summary>
    private void ToolCancelExecution_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel { SelectedQueryTab: not null } vm)
            vm.SelectedQueryTab.CancelExecutionCommand.Execute(null);
    }

    /// <summary>在可视树中查找当前标签页的 SqlEditor。</summary>
    private static SqlEditor? FindSqlEditorInVisualTree(Control parent)
    {
        foreach (var descendant in parent.GetVisualDescendants())
        {
            if (descendant is SqlEditor editor)
                return editor;
        }
        return null;
    }

    /// <summary>美化当前 SQL（有选区则仅美化选区）。</summary>
    private void ToolFormat_Click(object? sender, RoutedEventArgs e)
    {
        var tabControl = this.FindControl<TabControl>("QueryTabsControl");
        var editor = tabControl is not null ? FindSqlEditorInVisualTree(tabControl) : null;
        editor?.Format();
    }

    /// <summary>把 SQL 插入到当前查询编辑器光标处（脚本库/查询历史共用）。</summary>
    private void InsertSqlToCurrentEditor(string sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return;
        }

        var tabControl = this.FindControl<TabControl>("QueryTabsControl");
        var editor = tabControl is not null ? FindSqlEditorInVisualTree(tabControl) : null;
        if (editor is not null)
        {
            editor.InsertAtCaret(sql);
        }
        else if (DataContext is MainWindowViewModel { SelectedQueryTab: not null } vm)
        {
            vm.SelectedQueryTab.SqlText += (vm.SelectedQueryTab.SqlText.Length > 0 ? Environment.NewLine : string.Empty) + sql;
        }
    }

    /// <summary>打开查询历史窗口。</summary>
    private void MenuQueryHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
        {
            return;
        }

        var vm = _services.GetRequiredService<QueryHistoryViewModel>();
        vm.InsertToEditorRequested = InsertSqlToCurrentEditor;
        new QueryHistoryWindow(vm).ShowDialog(this);
    }

    /// <summary>打开脚本库窗口。</summary>
    private async void MenuTemplates_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null) return;
        try
        {
            var vm = new TemplateManagerViewModel(
                _services.GetRequiredService<DatabaseManager.AppCore.Templating.ITemplateStore>(),
                _services.GetRequiredService<DatabaseManager.AppCore.Templating.ITemplateEngine>());
            await new TemplateManagerWindow(vm).ShowDialog(this);
        }
        catch (Exception ex) { await MessageBox.ShowAsync(this, ex.Message, "模板加载失败", MessageBoxIcon.Error, MessageBoxButton.OK); }
    }

    private void MenuScriptLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
        {
            return;
        }

        var vm = _services.GetRequiredService<ScriptLibraryViewModel>();
        vm.InsertToEditorRequested = InsertSqlToCurrentEditor;
        new ScriptLibraryWindow(vm).ShowDialog(this);
    }

    /// <summary>把当前编辑器中的 SQL 保存为脚本库条目。</summary>
    private void MenuSaveToLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (_services is null)
        {
            return;
        }

        var tabControl = this.FindControl<TabControl>("QueryTabsControl");
        var editor = tabControl is not null ? FindSqlEditorInVisualTree(tabControl) : null;

        // 选中文本优先；无选区时回退到当前标签全文。
        SaveSqlToLibrary(editor?.GetSelectedText());
    }

    /// <summary>获取当前 SQL 的执行计划（有选区时仅分析选区）。</summary>
    private async void ToolExplain_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var tabControl = this.FindControl<TabControl>("QueryTabsControl");
        var editor = tabControl is not null ? FindSqlEditorInVisualTree(tabControl) : null;

        // 选中文本优先；无选区时回退到当前标签全文。
        await ShowExecutionPlanCoreAsync(vm, editor?.GetSelectedText());
    }

    /// <summary>导出当前查询结果集为 CSV / JSON 文件。</summary>
    private async void ToolExportResults_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { SelectedQueryTab: not null } vm)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new global::Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "导出查询结果",
            SuggestedFileName = $"query-result-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = new[]
            {
                new global::Avalonia.Platform.Storage.FilePickerFileType("CSV 文件") { Patterns = new[] { "*.csv" } },
                new global::Avalonia.Platform.Storage.FilePickerFileType("JSON 文件") { Patterns = new[] { "*.json" } },
            },
        });

        if (file is null)
        {
            return;
        }

        var path = file.Path?.LocalPath ?? string.Empty;
        var format = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "JSON" : "CSV";
        await vm.SelectedQueryTab.ExportResultsAsync(path, format);
    }

    /// <summary>查询结果内联编辑：新增一行并滚动定位到该行。</summary>
    private void QueryAddRow_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentQueryTab is null)
            return;

        _currentQueryTab.AddRowForEdit(out var newRow);

        if (newRow is not null && FindDataGridInVisualTree(this) is { } grid)
        {
            grid.ScrollIntoView(newRow, null);
            grid.SelectedItem = newRow;
        }
    }

    /// <summary>查询结果内联编辑：删除选中的行（保存时生效）。</summary>
    private void QueryRemoveRow_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentQueryTab is null)
            return;

        if (FindDataGridInVisualTree(this)?.SelectedItem is QueryResultRow selected)
        {
            _currentQueryTab.RemoveRowForEdit(selected);
        }
    }

    /// <summary>查询结果内联编辑：还原全部未保存改动。</summary>
    private void QueryRevert_Click(object? sender, RoutedEventArgs e)
    {
        _currentQueryTab?.RevertEdits();
    }

    private async void QueryRecord_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentQueryTab is not { IsResultEditable: true } tab || FindDataGridInVisualTree(this)?.SelectedItem is not QueryResultRow row) return;
        var connection = (DataContext as MainWindowViewModel)?.GetSelectedQueryConnection();
        await new RecordEditorWindow(tab, row, connection).ShowDialog(this);
    }
    private void QueryCompareResults_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: QueryTabViewModel tab } && tab.ResultSnapshots.Count > 0)
            new ResultCompareWindow(tab.ResultSnapshots.ToArray()).Show(this);
    }

    private async void QueryReplace_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentQueryTab is not { IsResultEditable: true } tab) return;
        var dialog = new Window { Title = "查找替换（当前筛选的全部行）", Width = 480, Height = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var column = new ComboBox { ItemsSource = tab.Columns, SelectedIndex = 0 };
        var find = new TextBox { PlaceholderText = "查找文本（区分大小写）" };
        var replacement = new TextBox { PlaceholderText = "替换为" };
        var status = new TextBlock { TextWrapping = global::Avalonia.Media.TextWrapping.Wrap };
        var preview = new Button { Content = "预览匹配行数" };
        var apply = new Button { Content = "应用替换到网格", IsEnabled = false };
        string? confirmed = null;
        string Signature() => $"{column.SelectedIndex}\0{find.Text}\0{replacement.Text}";
        preview.Click += (_, _) => { status.Text = $"匹配 {tab.ReplaceValues(column.SelectedIndex, find.Text ?? "", replacement.Text ?? "", false)} 行，应用后仍需点击保存。"; confirmed = Signature(); apply.IsEnabled = true; };
        apply.Click += (_, _) =>
        {
            if (confirmed != Signature()) { status.Text = "内容已变更，请重新预览。"; return; }
            tab.ReplaceValues(column.SelectedIndex, find.Text ?? "", replacement.Text ?? "", true); dialog.Close();
        };
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 10, Children = { column, find, replacement, preview, status, apply } };
        await dialog.ShowDialog(this);
    }

    #region 结果网格筛选/排序

    /// <summary>从筛选条控件解析出所在查询标签的 ViewModel 与相关控件。</summary>
    private static (QueryTabViewModel? Vm, ComboBox? ColumnCombo, ComboBox? OpCombo, TextBox? ValueBox)
        ResolveFilterBar(Control source)
    {
        if (source.DataContext is not QueryTabViewModel vm)
            return (null, null, null, null);

        var bar = source.FindAncestorOfType<StackPanel>()
                  ?? source.GetVisualAncestors().OfType<StackPanel>().FirstOrDefault(p => p.Name == "QueryFilterBar");
        if (bar is null)
            return (vm, null, null, null);

        var combos = bar.GetVisualDescendants().OfType<ComboBox>().ToList();
        return (
            vm,
            combos.FirstOrDefault(c => c.Name == "QueryFilterColumn"),
            combos.FirstOrDefault(c => c.Name == "QueryFilterOp"),
            bar.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "QueryFilterValue"));
    }

    /// <summary>应用当前筛选条中的条件到查询结果视图。</summary>
    private void QueryFilterApply_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control source)
            return;

        var (vm, columnCombo, opCombo, valueBox) = ResolveFilterBar(source);
        if (vm is null || columnCombo?.SelectedIndex is not int colIndex || colIndex < 0)
        {
            if (vm is not null)
            {
                vm.StatusMessage = "请先选择要筛选的列。";
            }
            return;
        }

        string op = (opCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "包含";
        string value = valueBox?.Text ?? string.Empty;
        vm.ApplyViewFilter(colIndex, op, value);
    }

    /// <summary>筛选值框内按 Enter 直接应用筛选。</summary>
    private void QueryFilterValue_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is Control source)
        {
            QueryFilterApply_Click(source, e);
            e.Handled = true;
        }
    }

    /// <summary>清除全部筛选与排序。</summary>
    private void QueryFilterClear_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not QueryTabViewModel vm)
            return;

        vm.ClearViewFilters();
        vm.SetViewSort(-1, null);
    }

    /// <summary>结果网格列头排序：重执行简单 SELECT，并以列序号生成跨方言 ORDER BY。</summary>
    private async void QueryResultGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        if (sender is not DataGrid grid || grid.DataContext is not QueryTabViewModel tab)
            return;

        int columnIndex = grid.Columns.IndexOf(e.Column);
        if (columnIndex < 0)
            return;

        e.Handled = true;
        await tab.SortByServerAsync(columnIndex);
    }

    /// <summary>排序方向切换（升序/降序/无排序）。</summary>
    private void QuerySortDirection_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || combo.SelectedIndex <= 0)
            return;

        if (combo.DataContext is not QueryTabViewModel vm)
            return;

        int columnIndex = 0;
        // 通过同栏的列选择框确定排序列。
        var bar = combo.FindAncestorOfType<StackPanel>();
        var columnCombo = bar?.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => c.Name == "QueryFilterColumn");
        if (columnCombo?.SelectedIndex is int idx && idx >= 0)
        {
            columnIndex = idx;
        }
        else
        {
            vm.StatusMessage = "请先选择要排序的列。";
            combo.SelectedIndex = 0;
            return;
        }

        bool? descending = combo.SelectedIndex switch
        {
            1 => false,
            2 => true,
            _ => null,
        };

        vm.SetViewSort(columnIndex, descending);
    }

    #endregion

    private void MenuRefresh_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            AppExceptionHandler.Run(() => vm.RefreshConnectionsAsync(_connectionLoading.Token), "刷新连接");
    }

    private void MenuExit_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    /// <summary>双击对象树节点：连接节点建立连接；类型文件夹懒加载具体对象；表/视图生成 SELECT 脚本。</summary>
    private async void ObjectsTree_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (ObjectsTree.SelectedItem is not DbObjectTreeNode node)
            return;

        // 加载中：再次双击 = 取消加载（连接/文件夹/子文件夹通用）。
        if (node.IsLoading)
        {
            node.LoadCts?.Cancel();
            return;
        }

        // 连接节点：双击连接/断开。
        if (node.NodeType == DbObjectTreeNodeType.Connection)
        {
            if (node.IsConnectionActive)
            {
                await vm.DisconnectConnectionNodeAsync(node);
            }
            else
            {
                await vm.ConnectConnectionNodeAsync(node);
                NotifySqlEditorsObjectTreeChanged(node);
                // 连接后自动展开连接节点以浏览对象。
                if (ObjectsTree.ContainerFromItem(node) is TreeViewItem tvi)
                {
                    tvi.IsExpanded = true;
                }
            }
            return;
        }

        // 找到所属连接节点以确定连接。
        var connectionNode = FindConnectionNode(node);
        if (connectionNode is null || !connectionNode.IsConnectionActive)
            return;
        string connectionName = connectionNode.Name;

        switch (node.NodeType)
        {
            case DbObjectTreeNodeType.Folder:
                await vm.ObjectsExplorer.LoadFolderChildrenAsync(node, connectionName);
                break;
            case DbObjectTreeNodeType.PrincipalFolder:
                await vm.ObjectsExplorer.LoadPrincipalFolderAsync(node);
                break;
            case DbObjectTreeNodeType.CatalogFolder:
                await vm.ObjectsExplorer.LoadCatalogFolderAsync(node);
                break;
            case DbObjectTreeNodeType.ChildFolder:
                await vm.ObjectsExplorer.LoadTableChildFolderAsync(node, connectionName);
                break;
            case DbObjectTreeNodeType.DbObject when node.DbObject is Table or View:
                vm.GenerateSelectScript(node);
                break;
            default:
                return;
        }
        NotifySqlEditorsObjectTreeChanged(connectionNode);
    }

    #region 多目标控件拖放（搜索框 / 过滤器值 / 过滤器列选择）

    // 跟踪已注册过拖放的控件，避免 TabControl SelectionChanged 时重复注册。
    private readonly HashSet<Control> _dropTargetRegistered = new();

    /// <summary>
    /// 找到当前选中的 TabItem 中的 QueryFilterBar，给内部的 QueryFilterColumn / QueryFilterValue 注册拖放。
    /// 每个控件只注册一次（用 HashSet 跟踪）。
    /// </summary>
    private void RegisterCurrentTabFilterDropTargets()
    {
        if (QueryTabsControl.SelectedItem is not Control selectedItem) return;

        var bar = selectedItem.GetVisualDescendants()
            .OfType<StackPanel>()
            .FirstOrDefault(p => p.Name == "QueryFilterBar");
        if (bar is null) return;

        var colCombo = bar.GetVisualDescendants().OfType<ComboBox>()
            .FirstOrDefault(c => c.Name == "QueryFilterColumn");
        var valueBox = bar.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.Name == "QueryFilterValue");

        if (colCombo is not null && _dropTargetRegistered.Add(colCombo))
            RegisterComboBoxDropTarget(colCombo);
        if (valueBox is not null && _dropTargetRegistered.Add(valueBox))
            RegisterTextDropTarget(valueBox, replaceContent: true);
    }

    /// <summary>为任意 TextBox 注册拖放：放置时用拖入文本替换（或追加）内容。</summary>
    private static void RegisterTextDropTarget(TextBox box, bool replaceContent = false)
    {
        DragDrop.SetAllowDrop(box, true);

        DragDrop.AddDragOverHandler(box, (_, e) =>
        {
            var text = e.DataTransfer.TryGetText();
            e.DragEffects = string.IsNullOrEmpty(text) ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
        });

        DragDrop.AddDropHandler(box, (_, e) =>
        {
            var text = e.DataTransfer.TryGetText();
            if (string.IsNullOrEmpty(text)) return;

            if (replaceContent)
            {
                box.Text = text;
            }
            else
            {
                var pos = box.SelectionStart;
                box.Text = box.Text?.Insert(pos, text) ?? text;
                box.SelectionStart = pos + text.Length;
            }

            box.Focus();
            e.Handled = true;
        });
    }

    /// <summary>为 ComboBox 注册拖放：放置列名时匹配 ItemsSource 中对应项。</summary>
    private static void RegisterComboBoxDropTarget(ComboBox combo)
    {
        DragDrop.SetAllowDrop(combo, true);

        DragDrop.AddDragOverHandler(combo, (_, e) =>
        {
            var text = e.DataTransfer.TryGetText();
            e.DragEffects = string.IsNullOrEmpty(text) ? DragDropEffects.None : DragDropEffects.Copy;
            e.Handled = true;
        });

        DragDrop.AddDropHandler(combo, (_, e) =>
        {
            var text = e.DataTransfer.TryGetText();
            if (string.IsNullOrEmpty(text)) return;

            // 尝试在 ItemsSource 中匹配同名项（支持 DataGridColumn / 简单字符串）
            if (combo.ItemsSource is System.Collections.IEnumerable items)
            {
                foreach (var item in items)
                {
                    // DataGridColumn 有 Header 属性
                    if (item is global::Avalonia.Controls.DataGridColumn col
                        && string.Equals(col.Header?.ToString(), text, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        break;
                    }
                    // 字符串项
                    if (item is string s && string.Equals(s, text, StringComparison.OrdinalIgnoreCase))
                    {
                        combo.SelectedItem = item;
                        break;
                    }
                }
            }

            combo.Focus();
            e.Handled = true;
        });
    }

    #endregion

    /// <summary>对象树右键菜单：使用 ObjectTreeContextMenuBuilder 按节点类型分发构建。</summary>
    private void ObjectsTree_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        // 关键修复：Avalonia 中右键单击不会改变 TreeView.SelectedItem。
        // 若继续使用 SelectedItem，菜单会作用到"上一次左键选中的其他节点"上（功能错位），
        // 且未选中任何节点时（首次打开对象树即右击）会完全无菜单。故从右键命中的树项解析目标节点。
        var node = ResolveContextNode(e);
        if (node is null)
            return;

        // 使用构建器模式按节点类型分发右键菜单（P2增强：含Compare/Migrate回调）
        var builder = CreateTreeMenuBuilder(vm);
        if (builder is null) return;
        builder.BuildAndShow(node, e);
    }

    /// <summary>
    /// 解析用户正在右键点击的目标树节点。
    /// Avalonia（与 WPF 一致）中右键单击不会改变 TreeView.SelectedItem，
    /// 因此需从 ContextRequested 事件的原始触发元素沿可视化树向上查找命中的 TreeViewItem，
    /// 取其 DataContext（DbObjectTreeNode）作为菜单作用目标；找不到时回退到当前选中节点。
    /// </summary>
    private DbObjectTreeNode? ResolveContextNode(ContextRequestedEventArgs e)
    {
        // 从右键事件源（Source 为引发事件的最底层 Interactive 控件）向上遍历可视化树，
        // 命中 TreeViewItem 后取其 DataContext（DbObjectTreeNode）作为菜单作用目标。
        var current = e.Source as Visual;
        while (current is not null)
        {
            if (current is TreeViewItem treeViewItem && treeViewItem.DataContext is DbObjectTreeNode node)
            {
                // 同步选中到被右键的节点，保证后续操作与界面高亮状态一致。
                ObjectsTree.SelectedItem = treeViewItem;
                return node;
            }
            current = current.GetVisualParent();
        }

        // 回退：未命中任何树项（如右键空白区）时使用当前选中节点。
        return ObjectsTree.SelectedItem as DbObjectTreeNode;
    }

    /// <summary>
    /// 对象树键盘快捷键（补齐右键菜单提示的快捷键，与菜单动作共用同一入口）：
    /// Enter=连接连接节点、F5=刷新/重新连接、F4=查看数据(SELECT)、F2=重命名、Delete=删除、Ctrl+C=复制名称。
    /// TreeView 先于主窗口收到 KeyDown，命中后置 Handled，避免同时触发全局快捷键
    /// （如 F5 执行查询、F4 刷新连接）；未命中的按键继续冒泡，保留原有全局行为。
    /// </summary>
    private async void ObjectsTree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        // 快捷键的作用目标为对象树当前选中节点。
        if (ObjectsTree.SelectedItem is not DbObjectTreeNode node)
            return;

        var builder = CreateTreeMenuBuilder(vm);
        if (builder is null) return;

        switch (e.Key)
        {
            case Key.Enter or Key.Return:
                // 连接节点未连接时：Enter 连接（对应菜单「连接\tEnter」）；
                // 已连接时交由 TreeViewItem 内置按键行为（展开/双击语义）处理，不重复动作。
                if (node.NodeType == DbObjectTreeNodeType.Connection && !node.IsConnectionActive)
                {
                    e.Handled = true;
                    await builder.ConnectAsync(node);
                }
                break;

            case Key.F5:
                // 刷新节点 / 重新连接（对应菜单「刷新\tF5」「重新连接\tF5」）
                e.Handled = true;
                await builder.RefreshAsync(node);
                break;

            case Key.F4:
                // 查看数据（对应菜单「查看数据 (SELECT)\tF4」），仅表/视图节点生效；
                // 其余节点保留全局 F5/F4 行为（F4 刷新连接列表）。
                if (node.NodeType == DbObjectTreeNodeType.DbObject && node.DbObject is Table or View)
                {
                    e.Handled = true;
                    vm.GenerateSelectScript(node);
                }
                break;

            case Key.F2:
                // 重命名（对应菜单「重命名...\tF2」）
                if (node.NodeType is DbObjectTreeNodeType.Connection
                    or DbObjectTreeNodeType.DbObject
                    or DbObjectTreeNodeType.ChildObject)
                {
                    e.Handled = true;
                    await builder.RenameAsync(node);
                }
                break;

            case Key.Delete:
                // 删除（对应菜单「删除\tDelete」）
                if (node.NodeType is DbObjectTreeNodeType.Connection
                    or DbObjectTreeNodeType.Database
                    or DbObjectTreeNodeType.DbObject
                    or DbObjectTreeNodeType.ChildObject)
                {
                    e.Handled = true;
                    await builder.DeleteAsync(node);
                }
                break;

            case Key.C when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                // 复制名称（对应菜单「复制名称\tCtrl+C」）
                e.Handled = true;
                builder.CopyName(node);
                break;
        }
    }

    /// <summary>创建对象树菜单构建器（右键菜单与键盘快捷键共用同一组动作入口，保证行为一致）。</summary>
    private ObjectTreeContextMenuBuilder? CreateTreeMenuBuilder(MainWindowViewModel vm)
    {
        var connectionService = _services?.GetService<IDbConnectionService>();
        if (connectionService is null) return null;
        var ddlService = _services?.GetService<IDdlService>();

        return new ObjectTreeContextMenuBuilder(
            vm,
            ObjectsTree,
            asyncAction: action => AppExceptionHandler.Run(action, "对象树操作"),
            connectionService: connectionService,
            ddlService: ddlService,
            openConnectionManager: () => AppExceptionHandler.Run(OpenConnectionManagerAsync, "打开连接管理"),
            openTableDesigner: (n, isNew) => AppExceptionHandler.Run(
                () => isNew ? OpenNewTableDesignerAsync(n) : OpenTableDesignerAsync(n), "打开表设计器"),
            openExportWindow: n => AppExceptionHandler.Run(() => OpenExportWindowForTableAsync(n), "打开导出窗口"),
            openImportWindow: n => AppExceptionHandler.Run(() => OpenImportWindowForTableAsync(n), "打开导入窗口"),
            openSchemaCompare: n => AppExceptionHandler.Run(() => OpenSchemaCompareForNodeAsync(n), "打开结构对比"),
            openDataCompare: n => AppExceptionHandler.Run(() => OpenDataCompareForNodeAsync(n), "打开数据对比"),
            openConvert: n => AppExceptionHandler.Run(() => OpenConvertForNodeAsync(n), "打开数据库转换"),
            openBackup: (n, restore) => AppExceptionHandler.Run(() => OpenBackupForNodeAsync(n, restore), "打开备份/恢复"),
            openDatabaseProperties: n => AppExceptionHandler.Run(() => OpenDatabasePropertiesAsync(n), "查看数据库属性"),
            requireDeleteNameConfirmation: () => _appSettings?.Settings.RequireDeleteNameConfirmation ?? true,
            openUserManagement: (n, action) => AppExceptionHandler.Run(() => OpenUserManagementForNodeAsync(n, action), "用户与角色管理"));
    }

    private async Task OpenBackupForNodeAsync(DbObjectTreeNode node, bool restore)
    {
        if (_services is null || node.GetConnectionSnapshot() is not { } connection) return;
        if (restore && DataContext is MainWindowViewModel vm
            && (_services.GetRequiredService<IQueryService>().IsTransactionActive(connection.Name)
                || vm.QueryTabs.Any(t => string.Equals(t.ConnectionName, connection.Name, StringComparison.OrdinalIgnoreCase)
                    && (t.IsExecuting || t.IsSavingChanges || t.HasPendingChanges))))
        {
            vm.QueryEditor.StatusMessage = "请先结束查询、保存或还原数据修改，并提交或回滚事务后再恢复数据库。";
            return;
        }
        var window = new BackupWindow(_services.GetRequiredService<BackupViewModel>(), connection, restore);
        await window.ShowDialog<object?>(this);
    }

    private async Task OpenDatabasePropertiesAsync(DbObjectTreeNode node)
    {
        if (_services is null || node.GetConnectionSnapshot() is not { } connection) return;
        var window = new DatabasePropertiesWindow(connection, node.Name,
            _services.GetRequiredService<DatabasePropertiesService>());
        await window.ShowDialog<object?>(this);
    }

    /// <summary>P2: 为节点打开结构对比窗口。</summary>
    private async Task OpenSchemaCompareForNodeAsync(DbObjectTreeNode node)
    {
        if (_services is null) return;
        
        var compareVm = _services.GetRequiredService<SchemaCompareViewModel>();
        var window = new SchemaCompareWindow(compareVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>P2: 为节点打开数据对比窗口。</summary>
    private async Task OpenDataCompareForNodeAsync(DbObjectTreeNode node)
    {
        if (_services is null) return;
        
        var dataCompareVm = _services.GetRequiredService<DataCompareViewModel>();
        var window = new DataCompareWindow(dataCompareVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>P2: 为节点打开数据库转换窗口。</summary>
    private async Task OpenConvertForNodeAsync(DbObjectTreeNode node)
    {
        if (_services is null) return;
        
        var convertVm = _services.GetRequiredService<ConvertViewModel>();
        var window = new ConvertWindow(convertVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开导出窗口并预填表信息（P1：表节点右键导出数据）。</summary>
    private async Task OpenExportWindowForTableAsync(DbObjectTreeNode node)
    {
        if (_services is null || node.DbObject is not Table)
            return;

        var exportVm = _services.GetRequiredService<ExportViewModel>();
        
        // 预填充连接和表信息
        var connectionNode = FindConnectionNode(node);
        if (connectionNode?.Connection is not null)
        {
            await exportVm.RefreshConnectionsAsync(_connectionLoading.Token);
            // 选中对应连接
            var conn = exportVm.Connections.FirstOrDefault(c => 
                string.Equals(c.Id, connectionNode.Connection.Id, StringComparison.OrdinalIgnoreCase));
            if (conn is not null)
            {
                exportVm.SelectedConnection = conn;
            }
        }

        var window = new ExportWindow(exportVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>打开导入窗口并预填表信息（P1：表节点右键导入数据）。</summary>
    private async Task OpenImportWindowForTableAsync(DbObjectTreeNode node)
    {
        if (_services is null || node.DbObject is not Table)
            return;

        var importVm = _services.GetRequiredService<ImportViewModel>();
        
        // 预填充连接和表信息
        var connectionNode = FindConnectionNode(node);
        if (connectionNode?.Connection is not null)
        {
            await importVm.RefreshConnectionsAsync(_connectionLoading.Token);
            // 选中对应连接
            var conn = importVm.Connections.FirstOrDefault(c => 
                string.Equals(c.Id, connectionNode.Connection.Id, StringComparison.OrdinalIgnoreCase));
            if (conn is not null)
            {
                importVm.SelectedConnection = conn;
            }
        }

        var window = new ImportWindow(importVm);
        await window.ShowDialog<object?>(this);
    }

    /// <summary>刷新当前查询标签的 DataGrid 列监听（切换标签时动态重建列）。</summary>
    private void RefreshQueryTabColumnListener()
    {
        if (DataContext is not MainWindowViewModel currentVm)
            return;

        // 移除旧监听
        if (_currentQueryTab is not null)
        {
            _currentQueryTab.Columns.CollectionChanged -= QueryTabColumns_CollectionChanged;
            _currentQueryTab.PropertyChanged -= CurrentQueryTab_PropertyChanged;
        }

        // 指向当前选中的查询标签
        _currentQueryTab = currentVm.SelectedQueryTab;

        if (_currentQueryTab is not null)
        {
            _currentQueryTab.Columns.CollectionChanged += QueryTabColumns_CollectionChanged;
            _currentQueryTab.PropertyChanged += CurrentQueryTab_PropertyChanged;
            // 立即触发一次列重建
            RebuildResultGridColumnsForAllTabs();
        }
    }

    /// <summary>查询标签列变化时，合并同一 UI 帧内的多次通知，避免重复遍历视觉树与重建列。</summary>
    private void QueryTabColumns_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => ScheduleResultGridColumnsRebuild();

    private void ScheduleResultGridColumnsRebuild()
    {
        if (_currentQueryTab is null || _resultGridRebuildPending) return;
        _resultGridRebuildPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _resultGridRebuildPending = false;
            RebuildResultGridColumnsForAllTabs();
        }, DispatcherPriority.Render);
    }

    /// <summary>
    /// 由于 DataGrid 在 DataTemplate 内部，需要在 TabControl 的 Visual Tree 中查找。
    /// TabControl 切换标签会重新实例化 DataTemplate 内容，因此对所有已物化的结果网格逐个重建。
    /// </summary>
    private void RebuildResultGridColumnsForAllTabs()
    {
        if (_currentQueryTab is null) return;

        var tabControl = this.FindControl<TabControl>("QueryTabsControl");
        if (tabControl is null) return;

        foreach (var descendant in tabControl.GetVisualDescendants())
        {
            if (descendant is DataGrid { Name: "QueryResultGrid" } grid)
            {
                RebuildResultGridColumns(grid, grid.DataContext as QueryTabViewModel ?? _currentQueryTab);
            }
        }
    }

    /// <summary>结果网格挂载到视觉树时基于自身 DataContext 重建列（覆盖切换标签后 DataTemplate 重新实例化的场景）。</summary>
    private void QueryResultGrid_AttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is DataGrid grid && grid.DataContext is QueryTabViewModel tabVm)
        {
            RebuildResultGridColumns(grid, tabVm);
        }
    }

    #region 查询结果"复制为格式"

    /// <summary>结果网格右键菜单：复制单元格 / 复制选中行为 CSV/制表符/JSON/Markdown/INSERT / 复制全部。</summary>
    private void QueryResultGrid_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not DataGrid grid || grid.DataContext is not QueryTabViewModel tab)
            return;

        // 右键不会改变 DataGrid 的选中（与对象树右键同理，见 TabHeader_ContextRequested 的注释）。
        // 右键未选中的行时先把该行置为当前选中，否则"复制选中行"会作用于上一次的旧选择；
        // 右键的行已在选中集合（含 Ctrl 多选）中时保留整组选择不动。
        if (e.Source is Visual source
            && source.GetSelfAndVisualAncestors().OfType<DataGridRow>().FirstOrDefault() is { } clickedRow
            && clickedRow.DataContext is QueryResultRow clickedItem
            && !grid.SelectedItems.Contains(clickedItem))
        {
            grid.SelectedIndex = clickedRow.Index;
        }

        // 显式打开菜单（与对象树/标签头一致）：ContextMenu 在事件处理期间才构建，
        // 若仅赋值 grid.ContextMenu 依赖框架自动打开，首次右键可能不弹出。
        var menu = new ContextMenu();

        var cellItem = new MenuItem { Header = "复制单元格" };
        cellItem.Click += async (_, _) => await CopyResultCellAsync(grid, tab);
        menu.Items.Add(cellItem);

        menu.Items.Add(new Separator());

        var rowsMenu = new MenuItem { Header = "复制选中行为" };
        foreach (var (label, format) in new[]
                 {
                     ("CSV", ResultCopyFormat.Csv),
                     ("制表符（粘贴到 Excel）", ResultCopyFormat.Tsv),
                     ("JSON", ResultCopyFormat.Json),
                     ("Markdown 表格", ResultCopyFormat.Markdown),
                     ("INSERT 语句", ResultCopyFormat.Insert),
                 })
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await CopyResultRowsAsync(grid, tab, format);
            rowsMenu.Items.Add(item);
        }

        menu.Items.Add(rowsMenu);

        var allMenu = new MenuItem { Header = "复制全部（当前结果集）" };
        foreach (var (label, format) in new[]
                 {
                     ("CSV", ResultCopyFormat.Csv),
                     ("JSON", ResultCopyFormat.Json),
                     ("Markdown 表格", ResultCopyFormat.Markdown),
                     ("INSERT 语句", ResultCopyFormat.Insert),
                 })
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await CopyAllResultsAsync(tab, format);
            allMenu.Items.Add(item);
        }

        menu.Items.Add(allMenu);

        menu.Open(grid);
        e.Handled = true;
    }

    /// <summary>复制当前单元格的值（当前行 × 当前列）。</summary>
    private async Task CopyResultCellAsync(DataGrid grid, QueryTabViewModel tab)
    {
        int columnIndex = grid.CurrentColumn is { } column ? grid.Columns.IndexOf(column) : -1;
        if (grid.SelectedItem is not QueryResultRow row || columnIndex < 0 || columnIndex >= tab.Columns.Count)
        {
            tab.StatusMessage = "请先选中一个单元格再复制。";
            return;
        }

        await CopyToClipboardAsync(row[columnIndex] ?? string.Empty);
        tab.StatusMessage = $"已复制单元格 [{tab.Columns[columnIndex]}] 的值。";
    }

    /// <summary>把选中的行复制为指定格式。</summary>
    private async Task CopyResultRowsAsync(DataGrid grid, QueryTabViewModel tab, ResultCopyFormat format)
    {
        var rows = grid.SelectedItems?.Cast<QueryResultRow>().ToList() ?? new List<QueryResultRow>();
        if (rows.Count == 0)
        {
            tab.StatusMessage = "请先选中要复制的行。";
            return;
        }

        await CopyResultRowsCoreAsync(tab, format, rows);
    }

    /// <summary>把全部可见结果行（筛选/排序后，不受分页限制）复制为指定格式。</summary>
    private async Task CopyAllResultsAsync(QueryTabViewModel tab, ResultCopyFormat format)
    {
        await CopyResultRowsCoreAsync(tab, format, tab.AllRows.ToList());
    }

    private async Task CopyResultRowsCoreAsync(QueryTabViewModel tab, ResultCopyFormat format, List<QueryResultRow> rows)
    {
        string tableName = tab.EditableTable is null
            ? "TABLE_NAME"
            : string.IsNullOrEmpty(tab.EditableTable.Schema)
                ? tab.EditableTable.Name
                : $"{tab.EditableTable.Schema}.{tab.EditableTable.Name}";
        var columns = tab.Columns.ToList();

        // 大结果集格式化可能耗时较长，移出 UI 线程，保持输入与滚动响应。
        var text = await Task.Run(() => ResultCopyFormatter.Format(format, columns, rows, tableName));
        await CopyToClipboardAsync(text);
        tab.StatusMessage = $"已复制 {rows.Count} 行为 {format}。";
    }

    private async Task CopyToClipboardAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    #endregion

    /// <summary>按查询标签的列集合重建指定结果网格的数据列（共享实现见 ResultGridHelper）。</summary>
    private static void RebuildResultGridColumns(DataGrid grid, QueryTabViewModel tabVm)
        => Controls.ResultGridHelper.RebuildColumns(grid, tabVm);

    /// <summary>在 Visual Tree 中查找指定名称的 DataGrid。</summary>
    private static DataGrid? FindDataGridInVisualTree(Control parent)
    {
        // 使用 GetVisualDescendants 遍历所有子控件
        foreach (var descendant in parent.GetVisualDescendants())
        {
            if (descendant is DataGrid { Name: "QueryResultGrid" } targetGrid)
            {
                return targetGrid;
            }
        }
        
        return null;
    }

    /// <summary>打开表设计器（修改已有表结构）。</summary>
    private async Task OpenTableDesignerAsync(DbObjectTreeNode node)
    {
        if (_services is null || DataContext is not MainWindowViewModel vm)
            return;

        if (node?.DbObject is not Table table)
            return;

        var connectionNode = FindConnectionNode(node);
        if (connectionNode is null || connectionNode.Connection is null)
        {
            vm.QueryEditor.StatusMessage = "请先连接对应连接。";
            return;
        }

        var designerVm = _services.GetRequiredService<TableDesignerViewModel>();
        bool ok = await designerVm.LoadAsync(
            connectionNode.Name,
            node.DatabaseName ?? vm.CurrentDatabase,
            table.Name,
            node.Schema,
            isNew: false);

        if (!ok)
        {
            vm.QueryEditor.StatusMessage = designerVm.StatusMessage;
            return;
        }

        var window = new TableDesignerWindow(designerVm);
        await window.ShowDialog<object?>(this);

        // 保存成功后重新加载过结构，同步刷新对象树节点，避免继续使用过期的表元数据。
        if (!designerVm.HasChanges)
            await vm.RefreshNodeAsync(node);
    }

    /// <summary>打开表设计器（在 Tables 文件夹上新建表）。</summary>
    private async Task OpenNewTableDesignerAsync(DbObjectTreeNode folderNode)
    {
        if (_services is null || DataContext is not MainWindowViewModel vm)
            return;

        if (folderNode?.NodeType != DbObjectTreeNodeType.Folder || folderNode.DatabaseObjectType != DatabaseObjectType.Table)
            return;

        var connectionNode = FindConnectionNode(folderNode);
        if (connectionNode is null || connectionNode.Connection is null)
        {
            vm.QueryEditor.StatusMessage = "请先连接对应连接。";
            return;
        }

        var designerVm = _services.GetRequiredService<TableDesignerViewModel>();
        bool ok = await designerVm.LoadAsync(
            connectionNode.Name,
            folderNode.DatabaseName ?? vm.CurrentDatabase,
            "NewTable",
            folderNode.Schema,
            isNew: true);

        if (!ok)
        {
            vm.QueryEditor.StatusMessage = designerVm.StatusMessage;
            return;
        }

        var window = new TableDesignerWindow(designerVm);
        await window.ShowDialog<object?>(this);

        // 新建/修改后刷新节点，展示最新表结构。
        await vm.RefreshNodeAsync(folderNode);
    }

    /// <summary>标签页头部右键菜单事件处理。</summary>
    private void TabHeader_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // 只响应鼠标右键触发的请求
        if (sender is Border border && border.Tag is QueryTabViewModel tab)
        {
            var menu = new ContextMenu();
            
            var closeItem = new MenuItem { Header = "关闭", Tag = tab };
            closeItem.Click += CloseTab_Click;
            menu.Items.Add(closeItem);
            
            var closeOtherItem = new MenuItem { Header = "关闭其他", Tag = tab };
            closeOtherItem.Click += CloseOtherTabs_Click;
            menu.Items.Add(closeOtherItem);
            
            var closeAllItem = new MenuItem { Header = "关闭所有" };
            closeAllItem.Click += CloseAllTabs_Click;
            menu.Items.Add(closeAllItem);
            
            menu.Items.Add(new Separator());
            
            var copyTitleItem = new MenuItem { Header = "复制标签标题", Tag = tab };
            copyTitleItem.Click += CopyTabTitle_Click;
            menu.Items.Add(copyTitleItem);
            
            // 在鼠标位置打开菜单
            menu.Open(this);
            e.Handled = true;
        }
    }

    /// <summary>关闭查询标签页（带未保存修改提示，用户取消则不关闭）。</summary>
    private async void CloseTab_Click(object? sender, RoutedEventArgs e)
    {
        QueryTabViewModel? tab = sender switch
        {
            Button { Tag: QueryTabViewModel t } => t,
            MenuItem { Tag: QueryTabViewModel t } => t,
            _ => null,
        };

        if (tab is null || DataContext is not MainWindowViewModel vm)
            return;

        await vm.CloseQueryTabAsync(tab);
    }

    /// <summary>关闭除当前标签外的所有其他标签（逐个带未保存提示，任一取消则停止后续）。</summary>
    private async void CloseOtherTabs_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: QueryTabViewModel currentTab } && DataContext is MainWindowViewModel vm)
        {
            // 收集需要关闭的标签（排除当前标签）
            var tabsToClose = vm.QueryTabs.Where(t => t != currentTab).ToList();
            foreach (var tab in tabsToClose)
            {
                if (!await vm.CloseQueryTabAsync(tab))
                    break;
            }
        }
    }

    /// <summary>关闭所有标签页（逐个带未保存提示，取消任一则停止后续）。</summary>
    private async void CloseAllTabs_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            // 复制列表以避免遍历时修改
            var allTabs = vm.QueryTabs.ToList();
            foreach (var tab in allTabs)
            {
                if (!await vm.CloseQueryTabAsync(tab))
                    break;
            }
        }
    }

    /// <summary>复制标签标题到剪贴板。</summary>
    private async void CopyTabTitle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: QueryTabViewModel tab } && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(tab.Title);
        }
    }

    /// <summary>请求确认丢弃未保存改动的回调（保留接口，当前无数据编辑 Tab，直接允许）。</summary>
    private Task<bool> RequestDiscardDataChangesAsync() => Task.FromResult(true);

    /// <summary>对可能写入数据或改变结构的 SQL 请求二次确认。</summary>
    private Task<bool> RequestDangerousExecutionAsync(string connectionName, string databaseName, string sql)
    {
        var preview = sql.Trim();
        if (preview.Length > 160)
            preview = $"{preview[..160]}...";

        return ConfirmQueryOperationAsync("确认执行危险 SQL", connectionName, databaseName,
            $"该语句可能修改数据或数据库结构，是否继续执行？\n\n{preview}");
    }

    private Task<bool> RequestAutoCommitConfirmationAsync(string connectionName, string? databaseName)
        => ConfirmQueryOperationAsync("确认提交当前事务", connectionName, databaseName,
            "开启自动提交会立即提交当前连接的活动事务，包括共享此事务的其他标签中已执行的修改。是否继续？");

    private Task<bool> RequestIndependentSaveAsync(string connectionName, string databaseName)
        => ConfirmQueryOperationAsync("确认保存数据修改", connectionName, databaseName,
            "保存会立即提交结果网格的修改。查询工具栏的回滚只影响查询事务。是否继续？");

    private async Task<bool> ConfirmQueryOperationAsync(string title, string connectionName, string? databaseName, string message)
    {
        var connection = (DataContext as MainWindowViewModel)?.GetQueryConnection(connectionName, databaseName);
        var server = connection?.Server;
        var address = string.IsNullOrWhiteSpace(server) ? string.Empty : $"\n服务器：{server}";
        if (address.Length > 0 && !string.IsNullOrWhiteSpace(connection?.Port)) address += $"（端口 {connection.Port}）";
        var database = connection?.Database ?? databaseName;
        var target = $"连接：{connectionName}{address}\n数据库：{(string.IsNullOrWhiteSpace(database) ? "连接默认值" : database)}";
        return await ConfirmDialog.ShowAsync(
            this,
            connection?.IsProduction == true ? $"生产连接 · {title}" : title,
            $"{target}\n\n{message}");
    }

    /// <summary>请求关闭标签页的回调：有未保存修改时弹出三选一（保存/不保存/取消）对话框。</summary>
    private async Task<bool> RequestCloseTabAsync(QueryTabViewModel tab)
    {
        if (tab.IsSavingChanges)
        {
            await MessageBox.ShowAsync(this,
                "请等待结果集修改保存完成后再关闭该标签页。",
                "正在保存数据", MessageBoxIcon.Warning, MessageBoxButton.OK);
            return false;
        }

        if (tab.IsExecuting && !await ConfirmDialog.ShowAsync(this, "查询正在运行",
            "关闭此页会请求取消当前查询。已经提交的数据库修改不会撤销。是否继续关闭？"))
            return false;

        if (tab.HasPendingChanges)
        {
            var dataResult = await ConfirmDialog.ShowWithCancelAsync(
                this,
                "未保存的数据修改",
                $"「{tab.Title}」的结果集有未保存的数据修改，是否保存后关闭？");
            if (dataResult == true)
            {
                await tab.SaveEditsAsync();
                if (tab.HasPendingChanges)
                    return false;
            }
            else if (dataResult is not false)
            {
                return false;
            }
        }

        if (!tab.IsModified)
            return true;

        var result = await ConfirmDialog.ShowWithCancelAsync(
            this,
            "未保存的更改",
            $"「{tab.Title}」有未保存的更改，是否保存？");
        switch (result)
        {
            case true:
                await SaveQueryTabContentAsync(tab);
                return !tab.IsModified;
            case false:
                tab.MarkAsSaved();
                return true;
            default:
                return false;
        }
    }

    /// <summary>保存指定查询标签的 SQL 内容；取消或未选中文件时不清除修改标记。</summary>
    private async Task SaveQueryTabContentAsync(QueryTabViewModel tab)
    {
        var storage = StorageProvider;
        var file = await storage.SaveFilePickerAsync(new global::Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "保存 SQL 脚本",
            SuggestedFileName = "query.sql",
            DefaultExtension = "sql",
            FileTypeChoices = new[] { new global::Avalonia.Platform.Storage.FilePickerFileType("SQL 脚本") { Patterns = new[] { "*.sql" } } },
        });

        if (file is null)
            return;

        var path = file.Path?.LocalPath ?? string.Empty;
        File.WriteAllText(path, tab.SqlText);
        tab.MarkAsSaved();
        tab.StatusMessage = $"已保存到 {Path.GetFileName(path)}。";
    }

    /// <summary>主窗口快捷键处理（对齐 DBeaver 快捷键）。</summary>
    private async void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        // 如果焦点在文本输入控件（如 TextBox），不拦截回车等键
        if (e.Key == Key.Enter && FocusManager.GetFocusedElement() is TextBox)
            return;

        if (DataContext is not MainWindowViewModel vm)
            return;

        // 检查修饰键
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);

        switch (e.Key)
        {
            case Key.F5:
                // F5：执行当前查询
                e.Handled = true;
                ToolExecute_Click(sender, e);
                break;

            case Key.N when ctrl:
                // Ctrl+N：新建查询
                e.Handled = true;
                vm.NewQuery();
                break;

            case Key.F11:
                // F11：切换专注模式
                e.Handled = true;
                ToggleFocusMode();
                break;

            case Key.W when ctrl:
                // Ctrl+W：关闭当前标签页（带未保存修改提示）
                e.Handled = true;
                if (vm.SelectedQueryTab is not null)
                {
                    await vm.CloseQueryTabAsync(vm.SelectedQueryTab);
                }
                break;

            case Key.S when ctrl:
                // Ctrl+S：保存当前脚本
                e.Handled = true;
                MenuSaveScript_Click(sender, e);
                break;

            case Key.O when ctrl:
                // Ctrl+O：打开脚本
                e.Handled = true;
                MenuOpenScript_Click(sender, e);
                break;

            case Key.D when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                // Ctrl+Shift+D：元数据搜索并定位（对齐 DBeaver Open Database Object）
                e.Handled = true;
                MenuSearch_Click(sender, e);
                break;

            case Key.H when ctrl:
                // Ctrl+H：元数据搜索（对齐 DBeaver Search）
                e.Handled = true;
                MenuSearch_Click(sender, e);
                break;

            case Key.F when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                // Ctrl+Shift+F：美化 SQL
                e.Handled = true;
                ToolFormat_Click(sender, e);
                break;

            case Key.F4:
                // F4：刷新对象树（对齐 DBeaver）
                e.Handled = true;
                await vm.RefreshConnectionsAsync(_connectionLoading.Token);
                break;

            case Key.Delete:
                // Delete：对象树焦点时由 ObjectsTree_KeyDown 处理（删除选中节点）
                break;
        }
    }
}

/// <summary>Toast 通知条目（仅主窗口 UI 使用）。</summary>
public sealed class ToastItem
{
    public string Title { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public string Accent { get; init; } = "#52657F";
}

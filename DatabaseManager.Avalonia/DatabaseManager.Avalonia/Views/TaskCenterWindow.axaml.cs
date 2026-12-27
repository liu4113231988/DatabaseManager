using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Views;

/// <summary>任务中心窗口：查看/取消本会话后台任务与跨会话历史。</summary>
public partial class TaskCenterWindow : Window
{
    private readonly TaskCenterViewModel? _vm;

    public TaskCenterWindow()
    {
        InitializeComponent();
    }

    public TaskCenterWindow(TaskCenterViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_vm is not null) { _vm.PropertyChanged += OnTaskSelectionChanged; _vm.Open(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_vm is not null) { _vm.PropertyChanged -= OnTaskSelectionChanged; _vm.Close(); }
        base.OnClosed(e);
    }

    private void OnTaskSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskCenterViewModel.SelectedRun)) LiveLogPanel.ResetView();
        if (e.PropertyName == nameof(TaskCenterViewModel.SelectedHistory)) HistoryLogPanel.ResetView();
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

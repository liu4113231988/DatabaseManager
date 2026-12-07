using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.ViewModels;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// Schema 映射窗口（阶段 4）。对应原 WinForms <c>frmSchemaMapping</c>。
/// 配置源 Schema → 目标 Schema 的映射，供转换流程使用。
/// </summary>
public partial class SchemaMappingWindow : Window
{
    private readonly ConvertViewModel? _vm;

    public SchemaMappingWindow()
    {
        InitializeComponent();
    }

    public SchemaMappingWindow(ConvertViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
    }

    private void BtnAddMapping_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        if (!MappingGrid.CommitEdit()) return;

        _vm.AddSchemaMappingCommand.Execute(null);
        var mapping = _vm.SchemaMappings[^1];
        MappingGrid.SelectedItem = mapping;
        MappingGrid.ScrollIntoView(mapping, MappingGrid.Columns[0]);
        MappingGrid.CurrentColumn = MappingGrid.Columns[0];
        MappingGrid.Focus();
        MappingGrid.BeginEdit();
    }

    private void BtnRemoveMapping_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        if (MappingGrid.SelectedItem is SchemaMappingItem item)
        {
            _vm.RemoveSchemaMappingCommand.Execute(item);
        }
        else
        {
            _vm.StatusMessage = "请先选中要删除的映射行。";
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        e.Cancel = !MappingGrid.CommitEdit();
        base.OnClosing(e);
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();
}

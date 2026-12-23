using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DatabaseManager.AppCore.ViewModels;


namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 脚本预览与执行窗口：审阅由结构/数据对比生成的同步脚本，勾选后在目标库上执行。
/// </summary>
public partial class ScriptPreviewWindow : Window
{
    private readonly ScriptPreviewViewModel? _vm;

    public ScriptPreviewWindow()
    {
        InitializeComponent();
    }

    public ScriptPreviewWindow(ScriptPreviewViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_vm is null) return;

        // 执行前确认（列出脚本数与目标库）。
        _vm.RequestExecuteConfirm = async (target, count) =>
        {
            return await ConfirmDialog.ShowAsync(
                this,
                "确认执行脚本",
                $"将在目标库「{target}」上执行 {count} 项脚本。\n结构脚本按批执行，DDL 能否回滚取决于目标数据库；数据脚本按条目提交，后续失败或取消不会撤销已提交项。是否继续？");
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm?.Close(); // an already-started background task remains in the task center
        base.OnClosed(e);
    }

    private async void BtnSaveScripts_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.Scripts.Count == 0)
            return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存同步脚本",
            SuggestedFileName = $"sync-scripts-{DateTime.Now:yyyyMMdd-HHmmss}.sql",
            DefaultExtension = "sql",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("SQL 脚本") { Patterns = new[] { "*.sql" } },
                new FilePickerFileType("所有文件") { Patterns = new[] { "*" } },
            },
        });

        if (file is not null)
        {
            await _vm.SaveScriptsToFileAsync(file.Path?.LocalPath ?? string.Empty);
        }
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

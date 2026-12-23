using Avalonia.Controls;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.ViewModels;
using System.IO;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// JSON 查看器窗口。对应原 WinForms frmJsonViewer。
/// </summary>
public partial class JsonViewerWindow : Window
{
    private readonly JsonViewerViewModel? _vm;
    private readonly CancellationTokenSource _lifetime = new();
    private int _openVersion;

    public JsonViewerWindow()
    {
        InitializeComponent();
    }

    public JsonViewerWindow(JsonViewerViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
        Closed += (_,_) => { _lifetime.Cancel(); vm.CancelPending(); };
    }

    private async void BtnOpenFile_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        int version = ++_openVersion, revision = _vm.Revision;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new global::Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "打开 JSON 文件",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new global::Avalonia.Platform.Storage.FilePickerFileType("JSON 文件") { Patterns = new[] { "*.json" } },
                    new global::Avalonia.Platform.Storage.FilePickerFileType("所有文件") { Patterns = new[] { "*" } },
                },
            });
            if (files.Count > 0)
            {
                await using var stream = await files[0].OpenReadAsync();
                using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                var text = new System.Text.StringBuilder();
                char[] block = new char[8192]; int read;
                while ((read = await reader.ReadAsync(block.AsMemory(), _lifetime.Token)) > 0)
                {
                    if (text.Length + read > JsonViewerViewModel.MaxInputCharacters) throw new IOException("JSON 文件超过 4 Mi 个字符。");
                    text.Append(block, 0, read);
                }
                if (!IsVisible || version != _openVersion || revision != _vm.Revision) return;
                _vm.JsonText = text.ToString();
                await _vm.BuildTreeCommand.ExecuteAsync(null);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (IsVisible && version == _openVersion && revision == _vm.Revision) _vm.StatusMessage = $"打开失败：{ex.Message}"; }
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();
}

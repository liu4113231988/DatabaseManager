using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// JSON 查看器 ViewModel（工具菜单）。
/// 对应原 WinForms frmJsonViewer：输入/粘贴 JSON，格式化，树形展示。
/// </summary>
public partial class JsonViewerViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _jsonText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public ObservableCollection<JsonTreeNode> TreeNodes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDetail))]
    private JsonTreeNode? _selectedNode;

    public string? SelectedDetail => SelectedNode is { } node
        ? $"属性 / 索引：{node.Name ?? "(root)"}{Environment.NewLine}{node.ValueText}" : null;

    public bool HasTree => TreeNodes.Count > 0;

    public JsonViewerViewModel() => TreeNodes.CollectionChanged += (_, _) =>
    {
        if (TreeNodes.Count == 0) SelectedNode = null;
        OnPropertyChanged(nameof(HasTree));
    };

    public const int MaxInputCharacters = 4 * 1024 * 1024;
    private const int MaxTreeNodes = 3000;
    private CancellationTokenSource? _current;
    private int _revision;
    public int Revision => _revision;

    public void CancelPending()
    {
        _revision++;
        _current?.Cancel();
    }

    partial void OnJsonTextChanged(string value)
    {
        CancelPending(); TreeNodes.Clear(); StatusMessage = "";
    }

    [RelayCommand]
    private Task FormatAsync() => ParseAsync(format: true);

    [RelayCommand]
    private Task BuildTreeAsync() => ParseAsync(format: false);

    private async Task ParseAsync(bool format)
    {
        CancelPending();
        using var cts = new CancellationTokenSource(); _current = cts;
        var text = JsonText; int revision = _revision;
        try
        {
            if (string.IsNullOrWhiteSpace(text)) { TreeNodes.Clear(); StatusMessage = "请输入 JSON 内容。"; return; }
            if (text.Length > MaxInputCharacters || format && text.Length > 256 * 1024)
            {
                StatusMessage = format ? "格式化最多支持 256 Ki 个字符；原文未更改，可单独加载树。" : "树形预览最多支持 4 Mi 个字符。";
                return;
            }
            StatusMessage = "正在处理 JSON…";
            var result = await Task.Run(() =>
            {
                using var doc = JsonDocument.Parse(text);
                var state = new TreeBudget(cts.Token);
                var root = CreateNode(null, doc.RootElement, state);
                string? pretty = null;
                if (format)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    using var buffer = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
                        doc.RootElement.WriteTo(writer);
                    if (buffer.Length > MaxInputCharacters)
                        throw new ArgumentException("格式化结果超出预览限制，原文未更改。");
                    pretty = Encoding.UTF8.GetString(buffer.ToArray());
                }
                return (root, pretty, state.Truncated);
            }, cts.Token);
            if (_revision != revision || cts.IsCancellationRequested) return;
            if (result.pretty is not null) JsonText = result.pretty;
            TreeNodes.Clear(); TreeNodes.Add(result.root);
            StatusMessage = result.Truncated ? $"树预览仅显示前 {MaxTreeNodes} 个节点，原始数据未截断。" : "已加载 JSON 树。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            if (_revision == revision) { TreeNodes.Clear(); StatusMessage = $"解析失败：{ex.Message}"; }
        }
        finally { if (ReferenceEquals(_current, cts)) _current = null; }
    }

    [RelayCommand]
    private void Clear()
    {
        CancelPending(); JsonText = string.Empty; TreeNodes.Clear(); StatusMessage = string.Empty;
    }

    private sealed class TreeBudget(CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
        public int Count;
        public bool Truncated;
    }

    private static JsonTreeNode CreateNode(string? name, JsonElement token, TreeBudget state)
    {
        state.Token.ThrowIfCancellationRequested(); state.Count++;
        string display;
        var node = new JsonTreeNode { Name = name };

        switch (token.ValueKind)
        {
            case JsonValueKind.Object:
                display = name is null ? "{…}" : $"{Preview(name)}: {{…}}";
                node.DisplayText = display;
                node.ValueText = "对象（展开子节点查看具体值）";
                foreach (var prop in token.EnumerateObject())
                {
                    if (state.Count >= MaxTreeNodes) { state.Truncated = true; break; }
                    node.Children.Add(CreateNode(prop.Name, prop.Value, state));
                }
                break;
            case JsonValueKind.Array:
                display = name is null ? "[…]" : $"{Preview(name)}: […]";
                node.DisplayText = display;
                node.ValueText = "数组（展开子节点查看具体值）";
                int idx = 0;
                foreach (var child in token.EnumerateArray())
                {
                    if (state.Count >= MaxTreeNodes) { state.Truncated = true; break; }
                    node.Children.Add(CreateNode($"[{idx}]", child, state));
                    idx++;
                }
                break;
            default:
                // Preserve JSON literal escaping exactly, while preventing one huge
                // string or newline from turning a tree row into a giant text area.
                string valueStr = token.GetRawText();
                node.ValueText = valueStr;
                node.DisplayText = name is null ? Preview(valueStr) : $"{Preview(name)}: {Preview(valueStr)}";
                break;
        }

        return node;
    }

    private static string Preview(string text)
    {
        int length = Math.Min(text.Length, 120);
        return text[..length].Replace("\r", " ").Replace("\n", " ").Replace("\t", " ") + (text.Length > length ? "…" : "");
    }
}

/// <summary>JSON 树节点（用于 Avalonia TreeView）。</summary>
public partial class JsonTreeNode : ObservableObject
{
    [ObservableProperty]
    private string? _name;

    [ObservableProperty]
    private string _displayText = string.Empty;

    [ObservableProperty]
    private string _valueText = string.Empty;

    public ObservableCollection<JsonTreeNode> Children { get; } = new();

    public bool HasChildren => Children.Count > 0;
}

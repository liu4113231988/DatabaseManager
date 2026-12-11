using System.Text.Json;
using System.Text.Json.Serialization;

namespace DatabaseManager.AppCore.Services;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(List<ConnectionVisualInfo>))]
internal partial class ConnectionVisualJsonContext : JsonSerializerContext;

/// <summary>
/// 连接可视化标注（分组与颜色标签）。侧车存储于 Profiles\connection-visuals.json，
/// 按连接 Id 关联，不改动底层连接 Profile 的数据结构。
/// </summary>
public class ConnectionVisualInfo
{
    public string ConnectionId { get; set; } = string.Empty;

    public string ConnectionName { get; set; } = string.Empty;

    /// <summary>分组名（空表示未分组）。</summary>
    public string? Group { get; set; }

    /// <summary>颜色标签（hex，如 #1E88E5；空表示无色）。</summary>
    public string? ColorTag { get; set; }

    /// <summary>KingbaseES 服务端兼容模式（连接档案尚无字段时由侧车保存）。</summary>
    public string? KingbaseCompatibilityMode { get; set; }

    public bool DuckDbReadOnly { get; set; }
}

/// <summary>连接可视化标注服务。</summary>
public interface IConnectionVisualService
{
    /// <summary>读取全部标注。</summary>
    IReadOnlyList<ConnectionVisualInfo> GetAll();

    /// <summary>按连接 Id 查找标注（未设置时返回 null）。</summary>
    ConnectionVisualInfo? Find(string? connectionId);

    /// <summary>保存/更新标注及 KingbaseES 兼容模式（group/colorTag 传空串表示清除该项）。</summary>
    void Save(string connectionId, string connectionName, string? group, string? colorTag, string? kingbaseCompatibilityMode = null, bool? duckDbReadOnly = null);

    /// <summary>删除标注（连接被删除时调用）。</summary>
    void Remove(string connectionId);

    /// <summary>预置颜色标签（hex 列表，供连接编辑器选择）。</summary>
    IReadOnlyList<string> PaletteColors { get; }
}

/// <summary>
/// 默认实现：读取尽量容错，写入失败反馈给调用方。
/// </summary>
public class DefaultConnectionVisualService : IConnectionVisualService
{
    private static readonly object FileLock = new();
    private readonly string _filePath;
    private List<ConnectionVisualInfo> _items;

    public IReadOnlyList<string> PaletteColors { get; } = new[]
    {
        "#E53935", "#FB8C00", "#F6BF26", "#43A047", "#00ACC1",
        "#1E88E5", "#5E35B1", "#8E24AA", "#D81B60", "#6D4C41",
    };

    public DefaultConnectionVisualService()
        : this(Path.Combine(AppContext.BaseDirectory, "Profiles", "connection-visuals.json"))
    {
    }

    internal DefaultConnectionVisualService(string path)
    {
        _filePath = path;
        _items = LoadForDisplay();
    }

    public IReadOnlyList<ConnectionVisualInfo> GetAll()
    {
        lock (FileLock)
            return _items.ToList();
    }

    public ConnectionVisualInfo? Find(string? connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return null;
        lock (FileLock)
            return _items.FirstOrDefault(i => string.Equals(i.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
    }

    public void Save(string connectionId, string connectionName, string? group, string? colorTag, string? kingbaseCompatibilityMode = null, bool? duckDbReadOnly = null)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        group = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
        colorTag = string.IsNullOrWhiteSpace(colorTag) ? null : colorTag.Trim();
        kingbaseCompatibilityMode = string.IsNullOrWhiteSpace(kingbaseCompatibilityMode) ? null : kingbaseCompatibilityMode.Trim();

        lock (FileLock)
        {
            var items = Load();
            int index = items.FindIndex(i => string.Equals(i.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
            var item = new ConnectionVisualInfo
            {
                ConnectionId = index >= 0 ? items[index].ConnectionId : connectionId,
                ConnectionName = connectionName,
                Group = group,
                ColorTag = colorTag,
                KingbaseCompatibilityMode = kingbaseCompatibilityMode,
                DuckDbReadOnly = duckDbReadOnly ?? (index >= 0 && items[index].DuckDbReadOnly),
            };
            if (index < 0)
                items.Add(item);
            else
                items[index] = item;
            Persist(items);
        }
    }

    public void Remove(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        lock (FileLock)
        {
            var items = Load();
            if (items.RemoveAll(i => string.Equals(i.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) > 0)
                Persist(items);
        }
    }

    private List<ConnectionVisualInfo> Load()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(_filePath), ConnectionVisualJsonContext.Default.ListConnectionVisualInfo)
                   ?? new List<ConnectionVisualInfo>();
        }
        catch (FileNotFoundException)
        {
            return new List<ConnectionVisualInfo>();
        }
        catch (DirectoryNotFoundException)
        {
            return new List<ConnectionVisualInfo>();
        }
    }

    private List<ConnectionVisualInfo> LoadForDisplay()
    {
        try { return Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new List<ConnectionVisualInfo>();
        }
    }

    private void Persist(List<ConnectionVisualInfo> items)
    {
        ConnectionSidecarFile.Write(_filePath, JsonSerializer.Serialize(items, ConnectionVisualJsonContext.Default.ListConnectionVisualInfo));
        _items = items;
    }
}

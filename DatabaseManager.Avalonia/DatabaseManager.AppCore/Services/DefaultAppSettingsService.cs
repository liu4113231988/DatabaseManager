using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DatabaseManager.AppCore.Services;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJsonContext : JsonSerializerContext;

/// <summary>
/// 应用设置服务实现：JSON 文件存储（随程序目录 Profiles\），锁 + 静默容错（与 query-history 同范式）。
/// </summary>
public class DefaultAppSettingsService : IAppSettingsService
{
    private static readonly object FileLock = new();

    private readonly string _filePath;

    public AppSettings Settings { get; private set; }

    public DefaultAppSettingsService() : this(Path.Combine(AppContext.BaseDirectory, "Profiles", "app-settings.json")) { }

    public DefaultAppSettingsService(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        Settings = Load();
    }

    public void Save()
    {
        try { SaveExplicit(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine("Automatic settings save failed: " + ex.Message); }
    }

    public void SaveExplicit()
    {
        lock (FileLock)
        {
            Settings.Normalize();
            ConnectionSidecarFile.Write(_filePath, JsonSerializer.Serialize(Settings, AppSettingsJsonContext.Default.AppSettings));
        }
    }

    private AppSettings Load()
    {
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return new AppSettings();
                }

                var settings = JsonSerializer.Deserialize(File.ReadAllText(_filePath), AppSettingsJsonContext.Default.AppSettings)
                               ?? new AppSettings();
                settings.Normalize();
                return settings;
            }
            catch
            {
                return new AppSettings();
            }
        }
    }
}

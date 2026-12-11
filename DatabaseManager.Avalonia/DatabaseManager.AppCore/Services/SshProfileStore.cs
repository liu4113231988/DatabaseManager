using System.Text.Json;
using System.Text.Json.Serialization;
using DatabaseManager.AppCore.Models;
using DatabaseManager.Profile.Security;

namespace DatabaseManager.AppCore.Services;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(Dictionary<string, SshTunnelOptions>))]
[JsonSerializable(typeof(SshTunnelOptions))]
internal partial class SshProfileJsonContext : JsonSerializerContext;

public static class SshProfileStore
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> SessionSecrets = new();
    private static Dictionary<string, SshTunnelOptions>? _cachedItems;
    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "Profiles", "ssh-tunnels.json");

    private static Dictionary<string, SshTunnelOptions> Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), SshProfileJsonContext.Default.DictionaryStringSshTunnelOptions)
                   ?? new Dictionary<string, SshTunnelOptions>();
        }
        catch (FileNotFoundException)
        {
            return new Dictionary<string, SshTunnelOptions>();
        }
        catch (DirectoryNotFoundException)
        {
            return new Dictionary<string, SshTunnelOptions>();
        }
    }

    public static SshTunnelOptions? Find(string? id)
    {
        lock (Gate)
        {
            if (id is null) return null;
            Dictionary<string, SshTunnelOptions> items;
            try { items = _cachedItems ??= Load(FilePath); }
            catch (JsonException) { return null; } // Do not rewrite a corrupt JSON file on read.
            if (!items.TryGetValue(id, out var options)) return null;
            if (SessionSecrets.TryGetValue(id, out var secret))
            {
                options.Secret = secret;
            }
            else if (string.IsNullOrEmpty(options.EncryptedSecret))
            {
                options.Secret = "";
            }
            else
            {
                options.Secret = CredentialProtector.Default.Unprotect(options.EncryptedSecret, out bool needsMigration);
                if (needsMigration)
                {
                    var refreshed = Load(FilePath);
                    if (refreshed.TryGetValue(id, out var current) && current.EncryptedSecret == options.EncryptedSecret)
                    {
                        current.EncryptedSecret = CredentialProtector.Default.Protect(options.Secret);
                        Write(FilePath, refreshed);
                    }
                }
            }
            return options;
        }
    }

    public static void Save(string id, SshTunnelOptions? options, bool remember)
        => Save(FilePath, id, options, remember);

    internal static void Save(string path, string id, SshTunnelOptions? options, bool remember)
    {
        lock (Gate)
        {
            var items = Load(path);
            if (options is null)
            {
                if (items.Remove(id)) Write(path, items);
                SessionSecrets.Remove(id);
                return;
            }

            var copy = JsonSerializer.Deserialize(
                JsonSerializer.SerializeToUtf8Bytes(options, SshProfileJsonContext.Default.SshTunnelOptions),
                SshProfileJsonContext.Default.SshTunnelOptions)!;
            copy.EncryptedSecret = remember && options.Secret.Length > 0 ? CredentialProtector.Default.Protect(options.Secret) : "";
            items[id] = copy;
            Write(path, items);
            SessionSecrets[id] = options.Secret;
        }
    }

    private static void Write(string path, Dictionary<string, SshTunnelOptions> items)
    {
        ConnectionSidecarFile.Write(path, JsonSerializer.Serialize(items, SshProfileJsonContext.Default.DictionaryStringSshTunnelOptions));
        if (path == FilePath) _cachedItems = items;
    }
}

using DatabaseManager.AppCore.Models;
using System.Security.Cryptography;
using System.Text;

namespace DatabaseManager.AppCore.Services;

/// <summary>Stable profile identity and a non-secret snapshot of the selected route.</summary>
public static class ScheduleConnectionBinding
{
    public static bool Matches(ConnectionItem item, string? id, string? target)
        => !string.IsNullOrWhiteSpace(id) && string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(target, Capture(item), StringComparison.Ordinal);

    public static string Capture(ConnectionItem item)
    {
        // Names, display settings and passwords are not part of the route. Password rotation does not require rebinding.
        string?[] fields = [item.DatabaseType, item.Server, item.Port, item.Database, item.UserId,
            item.IntegratedSecurity ? "1" : "0", item.UseSsl ? "1" : "0", item.IsDba ? "1" : "0",
            item.DuckDbReadOnly ? "1" : "0", item.KingbaseCompatibilityMode,
            item.Ssh?.Enabled == true ? "1" : "0"];
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var field in fields) writer.Write(field ?? "");
            if (item.Ssh is { Enabled: true } ssh)
            {
                writer.Write(ssh.Host);
                writer.Write(ssh.Port);
                writer.Write(ssh.UserName);
                writer.Write(ssh.PrivateKeyPath);
                writer.Write(ssh.HostFingerprint);
            }
        }
        return "v1:" + Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    internal static async Task<ConnectionItem> ResolveAsync(IDbConnectionService connections,
        string? id, string? target, string? name, string? database, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException($"计划连接「{name}」未绑定。请编辑计划，重新选择并保存连接。");
        var item = await connections.GetConnectionByIdAsync(id, ct);
        if (item is null || !string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"计划连接「{name}」已删除或无法找到。请重新选择连接；不会改用同名连接。");
        if (!Matches(item, id, target))
            throw new InvalidOperationException($"计划连接「{item.Name}」的服务器、数据库或连接方式已变更。请核对后重新绑定。");

        var copy = item.Clone();
        if (!string.IsNullOrWhiteSpace(database)) copy.Database = database;
        return copy;
    }
}

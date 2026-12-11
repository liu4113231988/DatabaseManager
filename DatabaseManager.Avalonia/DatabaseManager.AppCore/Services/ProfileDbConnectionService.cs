using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.Profile.Manager;
using DatabaseManager.Profile.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 基于 <see cref="ConnectionProfileManager"/> / <see cref="AccountProfileManager"/> 的连接服务实现。
/// 复用 <c>DatabaseManager.Profile</c> 与 <c>DatabaseInterpreter</c> 完成连接的增删改查与连接测试。
/// </summary>
public class ProfileDbConnectionService : IDbConnectionService, IConnectionImportRollback
{
    private readonly IConnectionVisualService _visualService;

    public ProfileDbConnectionService(IConnectionVisualService visualService)
    {
        _visualService = visualService;
    }

    public IReadOnlyList<ConnectionItem> GetConnections()
        => GetConnectionsAsync().GetAwaiter().GetResult();

    public Task<IReadOnlyList<ConnectionItem>> GetConnectionsAsync(CancellationToken cancellationToken = default)
        // SQLite 的异步 API 仍可能同步访问配置库。
        => Task.Run<IReadOnlyList<ConnectionItem>>(async () =>
    {
        var result = new List<ConnectionItem>();

        foreach (var dbType in DbInterpreterHelper.GetDisplayDatabaseTypes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.AddRange(await GetConnectionsByTypeAsync(dbType.ToString()));
        }

        return result;
    }, cancellationToken);

    public IReadOnlyList<ConnectionItem> GetConnections(string databaseType)
    {
        return Task.Run(() => GetConnectionsByTypeAsync(databaseType)).GetAwaiter().GetResult();
    }

    private async Task<IReadOnlyList<ConnectionItem>> GetConnectionsByTypeAsync(string databaseType)
    {
        var result = new List<ConnectionItem>();

        var profiles = await ConnectionProfileManager.GetProfiles(databaseType);
        if (profiles is null)
            return result;

        foreach (var profile in profiles)
        {
            result.Add(ToItem(profile, databaseType));
        }

        return result;
    }

    public ConnectionItem? GetConnectionById(string id)
        => GetConnectionByIdAsync(id).GetAwaiter().GetResult();

    public Task<ConnectionItem?> GetConnectionByIdAsync(string id, CancellationToken cancellationToken = default)
        => Task.Run<ConnectionItem?>(async () =>
    {
        if (string.IsNullOrEmpty(id))
            return null;

        var profile = await ConnectionProfileManager.GetProfileById(id);
        if (profile is null)
            return null;

        return ToItem(profile, profile.DatabaseType);
    }, cancellationToken);

    public async Task<IReadOnlyList<string>> TestConnectionAsync(ConnectionItem connection, CancellationToken cancellationToken = default)
    {
        if (ConnectionHelper.ValidateEndpoint(connection) is { } error)
            throw new ArgumentException(error);

        // SSH 建连为同步阻塞操作（全局锁 + 最长 15s 超时），放到后台线程避免卡住 UI。
        var connectionInfo = await Task.Run(() => ConnectionHelper.ToConnectionInfo(connection), cancellationToken);

        var dbType = ParseDatabaseType(connection.DatabaseType);
        if (dbType == DatabaseType.KingbaseES)
        {
            var blockReason = KingbaseCompatibilityModes.GetConnectionBlockReason(connection.KingbaseCompatibilityMode);
            if (blockReason is not null)
                throw new NotSupportedException(blockReason);
        }

        var dbInterpreter = DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, new DbInterpreterOption());

        var databases = await dbInterpreter.GetDatabasesAsync().WaitAsync(cancellationToken);
        return databases.Select(d => d.Name).OrderBy(n => n).ToList();
    }

    public async Task<string?> SaveAsync(ConnectionItem connection, CancellationToken cancellationToken = default)
    {
        // 需要记住密码；否则不保存明文（底层会在 rememberPassword=false 时置空）。
        bool rememberPassword = connection.RememberPassword;

        var info = new ConnectionProfileInfo
        {
            Id = connection.Id,
            AccountId = connection.AccountId,
            DatabaseType = connection.DatabaseType,
            Name = connection.Name,
            Server = connection.Server,
            Port = connection.Port,
            ServerVersion = connection.ServerVersion,
            Database = connection.Database,
            IntegratedSecurity = connection.IntegratedSecurity,
            UserId = connection.UserId,
            Password = connection.Password,
            IsDba = connection.IsDba,
            UseSsl = connection.UseSsl,
        };

        var id = await Task.Run(() => ConnectionProfileManager.Save(info, rememberPassword), cancellationToken);
        if (!string.IsNullOrEmpty(id))
        {
            connection.Id = id;
            connection.AccountId = info.AccountId;
            SaveAdditionalSettings(" SSH 设置", () => SshProfileStore.Save(id, connection.Ssh, rememberPassword));
            SaveAdditionalSettings("分组、标签或连接模式", () =>
                _visualService.Save(id, connection.Name, connection.Group, connection.ColorTag,
                    connection.KingbaseCompatibilityMode, connection.DuckDbReadOnly));
        }

        return string.IsNullOrEmpty(id) ? null : id;
    }

    private static void SaveAdditionalSettings(string name, Action save)
    {
        try { save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                  or System.Security.Cryptography.CryptographicException)
        {
            throw new PartialConnectionSaveException(name, ex);
        }
    }

    public async Task<bool> DeleteAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var idList = ids?.ToList() ?? new List<string>();
        if (idList.Count == 0)
            return false;

        var deleted = await Task.Run(() => ConnectionProfileManager.Delete(idList), cancellationToken);
        if (deleted) foreach (var id in idList) SshProfileStore.Save(id, null, false);
        return deleted;
    }

    public Task<bool> IsNameExistedAsync(bool isAdd, string? accountId, string name, string? id, CancellationToken cancellationToken = default)
        => Task.Run(() => ConnectionProfileManager.IsNameExisted(isAdd, accountId, name, id), cancellationToken);

    public async Task RollbackImportAsync(IReadOnlyList<string> ids)
    {
        var imported = (await GetConnectionsAsync()).Where(c => c.Id is not null && ids.Contains(c.Id)).ToArray();
        if (!await DeleteAsync(ids)) throw new InvalidOperationException("无法清理导入连接。");
        foreach (var id in ids) _visualService.Remove(id);
        var referenced = (await GetConnectionsAsync()).Select(c => c.AccountId).ToHashSet();
        var accounts = imported.Select(c => c.AccountId).Where(id => !string.IsNullOrEmpty(id) && !referenced.Contains(id)).Distinct().Cast<string>().ToArray();
        if (accounts.Length > 0 && !await AccountProfileManager.Delete(accounts)) throw new InvalidOperationException("无法清理导入时创建的账号配置。");
    }

    private ConnectionItem ToItem(ConnectionProfileInfo profile, string databaseType)
    {
        var item = new ConnectionItem
        {
            Ssh = SshProfileStore.Find(profile.Id),
            Id = profile.Id,
            AccountId = profile.AccountId,
            DatabaseType = string.IsNullOrEmpty(profile.DatabaseType) ? databaseType : profile.DatabaseType,
            Name = profile.Name,
            Server = profile.Server,
            Port = profile.Port,
            ServerVersion = profile.ServerVersion,
            Database = profile.Database,
            IntegratedSecurity = profile.IntegratedSecurity,
            UserId = profile.UserId,
            Password = profile.Password,
            RememberPassword = !string.IsNullOrEmpty(profile.Password),
            IsDba = profile.IsDba,
            UseSsl = profile.UseSsl,
            Priority = profile.Priority,
        };

        // 合并侧车存储的分组与颜色标注。
        var visual = _visualService.Find(profile.Id);
        if (visual is not null)
        {
            item.Group = visual.Group;
            item.ColorTag = visual.ColorTag;
            item.KingbaseCompatibilityMode = visual.KingbaseCompatibilityMode;
            item.DuckDbReadOnly = visual.DuckDbReadOnly;
        }

        return item;
    }

    private static DatabaseType ParseDatabaseType(string databaseType)
    {
        if (Enum.TryParse<DatabaseType>(databaseType, true, out var type))
            return type;

        return DatabaseType.Unknown;
    }
}

namespace DatabaseManager.AppCore.Models;

/// <summary>
/// 连接项（AppCore 领域模型），对应底层 <c>ConnectionProfileInfo</c> / <c>AccountProfileInfo</c> 的 UI 无关抽象。
/// 用于连接管理窗口（列表展示）、连接测试等场景。
/// </summary>
public class ConnectionItem
{
    public SshTunnelOptions? Ssh { get; set; }
    /// <summary>连接（Connection）唯一标识。新增时为空。</summary>
    public string? Id { get; set; }

    /// <summary>账号（Account）标识，用于关联账号级配置。</summary>
    public string? AccountId { get; set; }

    /// <summary>数据库类型（SqlServer / MySql / Oracle / Postgres / Sqlite 等）。</summary>
    public string DatabaseType { get; set; } = string.Empty;

    /// <summary>连接名称（Profile 名称）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>服务器地址。</summary>
    public string Server { get; set; } = string.Empty;

    /// <summary>端口。</summary>
    public string? Port { get; set; }

    /// <summary>服务器版本。</summary>
    public string? ServerVersion { get; set; }

    /// <summary>目标数据库。</summary>
    public string Database { get; set; } = string.Empty;

    /// <summary>是否集成认证。</summary>
    public bool IntegratedSecurity { get; set; }

    /// <summary>用户名。</summary>
    public string? UserId { get; set; }

    /// <summary>密码。</summary>
    public string? Password { get; set; }

    /// <summary>是否 DBA。</summary>
    public bool IsDba { get; set; }

    /// <summary>是否使用 SSL。</summary>
    public bool UseSsl { get; set; }

    /// <summary>排序优先级。</summary>
    public int Priority { get; set; }

    /// <summary>是否记住密码。</summary>
    public bool RememberPassword { get; set; }

    /// <summary>分组名（由 IConnectionVisualService 侧车存储合并而来；空表示未分组）。</summary>
    public string? Group { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsProduction => Group?.Trim().ToUpperInvariant() is "生产" or "生产环境" or "PROD" or "PRODUCTION";

    /// <summary>颜色标签（hex，如 #1E88E5；空表示无色）。</summary>
    public string? ColorTag { get; set; }

    /// <summary>
    /// KingbaseES 连接对应的服务端兼容模式（Auto / Postgres / Oracle / SqlServer）。
    /// 该设置仅描述目标实例，不会由客户端改变服务端模式。
    /// </summary>
    public string? KingbaseCompatibilityMode { get; set; }

    /// <summary>DuckDB 是否以只读模式连接（ACCESS_MODE=READ_ONLY）。仅 DuckDB 类型使用。</summary>
    public bool DuckDbReadOnly { get; set; }

    /// <summary>展示用描述信息。</summary>
    public string Description =>
        string.IsNullOrEmpty(Name)
            ? $"{Server}{(string.IsNullOrEmpty(Port) ? "" : ":" + Port)}/{Database}"
            : $"{Name} ({Server}{(string.IsNullOrEmpty(Port) ? "" : ":" + Port)}/{Database})";

    /// <summary>生成一个新的空连接项（用于新增连接）。</summary>
    public static ConnectionItem New(string databaseType) => new()
    {
        DatabaseType = databaseType,
        RememberPassword = true,
    };

    /// <summary>复制配置供查询工具覆盖数据库，不修改已保存的连接。</summary>
    public ConnectionItem Clone()
    {
        var copy = (ConnectionItem)MemberwiseClone();
        copy.Ssh = Ssh?.Clone();
        return copy;
    }

    public bool HasSameExecutionTarget(ConnectionItem other)
    {
        static bool Same(string? left, string? right) => string.Equals(left ?? "", right ?? "", StringComparison.Ordinal);
        bool tunnelEnabled = Ssh?.Enabled == true;
        bool otherTunnelEnabled = other.Ssh?.Enabled == true;
        bool sameTunnel = tunnelEnabled == otherTunnelEnabled && (!tunnelEnabled ||
            (Same(Ssh!.Host, other.Ssh!.Host) && Ssh.Port == other.Ssh.Port
            && Same(Ssh.UserName, other.Ssh.UserName) && Same(Ssh.PrivateKeyPath, other.Ssh.PrivateKeyPath)
            && Same(Ssh.Secret, other.Ssh.Secret) && Same(Ssh.HostFingerprint, other.Ssh.HostFingerprint)));
        return (string.IsNullOrEmpty(Id) || string.IsNullOrEmpty(other.Id) || Same(Id, other.Id))
            && Same(DatabaseType, other.DatabaseType) && Same(Server, other.Server) && Same(Port, other.Port)
            && Same(Database, other.Database) && Same(ServerVersion, other.ServerVersion)
            && Same(UserId, other.UserId) && Same(Password, other.Password)
            && IntegratedSecurity == other.IntegratedSecurity && UseSsl == other.UseSsl && IsDba == other.IsDba
            && DuckDbReadOnly == other.DuckDbReadOnly && Same(KingbaseCompatibilityMode, other.KingbaseCompatibilityMode)
            && sameTunnel;
    }
}

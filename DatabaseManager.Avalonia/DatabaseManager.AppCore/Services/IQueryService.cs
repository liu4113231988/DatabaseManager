using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 查询服务。封装 SQL 查询执行、结果获取与事务管理（Commit / Rollback / Auto-commit）。
/// </summary>
public interface IQueryService
{
    /// <summary>使用独立自动提交连接执行后台 SQL，不依赖对象树连接状态或交互事务。</summary>
    Task<QueryResult> ExecuteStandaloneAsync(ConnectionItem connection, string sql,
        CancellationToken cancellationToken = default, int commandTimeoutSeconds = 600);

    /// <summary>执行一条 SQL 语句，返回查询结果（含列、行数据、受影响行数与耗时）。</summary>
    /// <param name="commandTimeoutSeconds">命令超时秒数；传入非正数时使用引擎默认值。</param>
    /// <param name="databaseName">当前数据库上下文；非空时覆盖连接配置中的默认库（Oracle/SQLite 除外）。</param>
    Task<QueryResult> ExecuteAsync(
        string connectionName,
        string sql,
        CancellationToken cancellationToken = default,
        int commandTimeoutSeconds = 60,
        string? databaseName = null);

    /// <summary>在指定数据库开启事务并进入手动提交模式。若已存在活动事务则返回 false。</summary>
    Task<bool> BeginTransactionAsync(string connectionName, CancellationToken cancellationToken = default, string? databaseName = null);

    /// <summary>提交当前事务并关闭事务连接。</summary>
    Task<bool> CommitAsync(string connectionName, CancellationToken cancellationToken = default);

    /// <summary>回滚当前事务并关闭事务连接。</summary>
    Task<bool> RollbackAsync(string connectionName, CancellationToken cancellationToken = default);

    /// <summary>查询当前连接是否处于活动事务中。</summary>
    bool IsTransactionActive(string connectionName);

    /// <summary>获取活动事务的数据库；没有事务时返回 null。</summary>
    string? GetTransactionDatabase(string connectionName);

    /// <summary>设置提交模式；启用自动提交时异步提交已有事务，失败返回 false 并保留手动模式。</summary>
    Task<bool> SetAutoCommitAsync(string connectionName, bool enabled, CancellationToken cancellationToken = default,
        bool commitActiveTransaction = true);

    /// <summary>获取当前连接是否处于自动提交模式。</summary>
    bool IsAutoCommit(string connectionName);

    /// <summary>立即拒绝新查询，等待当前操作完成后回滚事务并释放连接。</summary>
    Task CloseConnectionAsync(string connectionName);

    /// <summary>查询指定连接是否处于已连接状态（对象浏览器已建立连接）。</summary>
    bool IsConnected(string connectionName);

    /// <summary>读取当前绑定连接的方言。未绑定时不猜测会话的转义规则。</summary>
    string? GetConnectedDatabaseType(string connectionName) => null;

    /// <summary>标记指定连接为已连接（对象浏览器连接成功后调用）。</summary>
    void NotifyConnected(string connectionName);

    void NotifyConnected(ConnectionItem connection) => NotifyConnected(connection.Name);

    /// <summary>Check that the saved target still matches the connected profile.</summary>
    Task<bool> IsSavedTargetCurrentAsync(string connectionName, CancellationToken cancellationToken = default)
        => Task.FromResult(true);
}

using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 数据库 Schema 解析服务。封装对象浏览、表结构读取等能力。
/// 实现复用 <c>DatabaseInterpreter</c>。
/// </summary>
public interface IDbSchemaService
{
    /// <summary>返回当前支持的数据库类型列表。</summary>
    IReadOnlyList<string> GetSupportedDatabaseTypes();

    /// <summary>
    /// 获取指定连接下所有数据库的根节点列表。
    /// 每个数据库节点包含其 Schema → 类型文件夹（表/视图/存储过程/函数/序列/触发器）的树形结构。
    /// </summary>
    /// <param name="connectionName">连接名称。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<DbObjectTreeNode>> GetObjectTreeAsync(string connectionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按需加载指定数据库的 Schema 或类型文件夹。
    /// 用于需要连接到目标数据库才能读取 Schema 的引擎，避免首次连接时遍历所有数据库。
    /// </summary>
    Task<IReadOnlyList<DbObjectTreeNode>> GetDatabaseChildrenAsync(
        string connectionName,
        string databaseName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 加载某类型文件夹下的具体对象子节点。
    /// 用于按需展开时获取某数据库下某类对象（如表、视图、存储过程等）。
    /// </summary>
    /// <param name="connectionName">连接名称。</param>
    /// <param name="databaseName">数据库名。</param>
    /// <param name="objectType">数据库对象类型。</param>
    /// <param name="schema">Schema 名（可为空）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<DbObjectTreeNode>> GetDbObjectNodesAsync(
        string connectionName,
        string databaseName,
        DatabaseObjectType objectType,
        string? schema = null,
        CancellationToken cancellationToken = default);

    /// <summary>补全按指定连接、库和可选的精确 Schema/对象名称读取表及视图，不展开对象树。</summary>
    async Task<IReadOnlyList<DbObjectTreeNode>> GetCompletionObjectsAsync(ConnectionItem expected, string database,
        string? schema, string? name, CancellationToken cancellationToken = default)
    {
        var tables = await GetDbObjectNodesAsync(expected.Name,database,DatabaseObjectType.Table,schema,cancellationToken);
        var views = await GetDbObjectNodesAsync(expected.Name,database,DatabaseObjectType.View,schema,cancellationToken);
        return tables.Concat(views).Where(n=>name is null || string.Equals(n.Name,name,StringComparison.Ordinal)).ToArray();
    }

    /// <summary>指定补全连接的表/视图字段；生产实现校验保存的连接身份与目标。</summary>
    Task<IReadOnlyList<DbObjectTreeNode>> GetCompletionColumnsAsync(ConnectionItem expected,string database,
        DatabaseObject tableOrView,bool isView,CancellationToken cancellationToken=default)
        => GetTableChildNodesAsync(expected.Name,database,DbObjectChildType.Column,tableOrView,isView,cancellationToken);

    /// <summary>按连接级或数据库级目录读取当前账号可见的安全主体。</summary>
    Task<IReadOnlyList<DbObjectTreeNode>> GetPrincipalNodesAsync(
        string connectionName, DbPrincipalKind kind, string? databaseName, CancellationToken cancellationToken = default);

    /// <summary>读取管理型只读目录（扩展/表空间/分区方案/分区函数）的节点。</summary>
    Task<IReadOnlyList<DbObjectTreeNode>> GetCatalogNodesAsync(
        string connectionName, DbCatalogKind kind, string? databaseName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 判断当前连接下的数据库是否为多 Schema 结构（Oracle/Postgres 等）。
    /// </summary>
    /// <param name="databaseName">数据库名。</param>
    /// <param name="connectionName">连接名称。</param>
    Task<bool> HasMultipleSchemasAsync(string connectionName, string databaseName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取指定数据库下的 Schema 列表（Oracle/Postgres 等）。
    /// </summary>
    Task<IReadOnlyList<DbObjectTreeNode>> GetSchemasAsync(string connectionName, string databaseName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 加载表/视图的子类型文件夹下的具体子对象（列/索引/键/约束/触发器）。
    /// </summary>
    /// <param name="connectionName">连接名称。</param>
    /// <param name="databaseName">数据库名。</param>
    /// <param name="childFolderType">子类型文件夹类型（列/索引/键/约束/触发器）。</param>
    /// <param name="tableOrView">所属表或视图。</param>
    /// <param name="isForView">是否为视图（列类型不同）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<DbObjectTreeNode>> GetTableChildNodesAsync(
        string connectionName,
        string databaseName,
        DbObjectChildType childFolderType,
        DatabaseObject tableOrView,
        bool isForView = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 元数据搜索：按关键字模糊匹配表 / 视图 / 列 / 存储过程 / 函数 / 序列名称。
    /// 未指定数据库时跨该连接下的数据库逐个搜索；指定数据库或 Schema 时只搜索该范围。
    /// </summary>
    /// <param name="connectionName">连接名称。</param>
    /// <param name="keyword">关键字（不区分大小写的包含匹配）。</param>
    /// <param name="limitPerKind">单个类别的结果数上限。</param>
    /// <param name="databaseName">限定搜索的数据库名；为空时搜索连接下所有可枚举的数据库。</param>
    /// <param name="schema">限定搜索的 Schema；为空时搜索数据库下所有 Schema。</param>
    /// <param name="onWarning">部分元数据读取失败时的告警回调，避免把权限/连接错误呈现为「0 条结果」。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<SearchResultItem>> SearchMetadataAsync(
        string connectionName,
        string keyword,
        int limitPerKind = 100,
        string? databaseName = null,
        string? schema = null,
        Action<string>? onWarning = null,
        CancellationToken cancellationToken = default);
}

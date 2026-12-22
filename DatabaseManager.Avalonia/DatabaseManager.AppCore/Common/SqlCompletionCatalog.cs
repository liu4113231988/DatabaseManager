using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Common;

/// <summary>
/// SQL 补全用的对象目录快照。一次遍历连接子树，缓存按数据库分组且按名称排序的候选节点，
/// 避免每次按键重复递归整棵对象树（含列、索引等子对象）。
/// </summary>
public sealed class SqlCompletionCatalog
{
    private readonly DbObjectTreeNode _connection;
    private readonly bool _caseSensitiveDatabase;
    private readonly DbObjectTreeNode[] _allObjects;
    private readonly Dictionary<string, DbObjectTreeNode[]> _objectsByDatabase;

    private SqlCompletionCatalog(DbObjectTreeNode connection, bool caseSensitiveDatabase,
        DbObjectTreeNode[] allObjects, Dictionary<string, DbObjectTreeNode[]> objectsByDatabase)
    {
        _connection = connection;
        _caseSensitiveDatabase = caseSensitiveDatabase;
        _allObjects = allObjects;
        _objectsByDatabase = objectsByDatabase;
    }

    public DbObjectTreeNode Connection => _connection;

    /// <summary>构建指定连接的补全目录；连接节点不存在时返回 null。</summary>
    public static SqlCompletionCatalog? Build(IEnumerable<DbObjectTreeNode>? roots, string connectionName)
    {
        var connection = SqlCompletion.Connection(roots, connectionName);
        if (connection is null) return null;

        bool caseSensitive = connection.Connection?.DatabaseType is DatabaseTypeNames.Postgres or DatabaseTypeNames.KingbaseES;
        var groups = new Dictionary<string, List<DbObjectTreeNode>>(
            caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var all = new List<DbObjectTreeNode>();

        foreach (var node in Descendants(connection))
        {
            if (node.NodeType != DbObjectTreeNodeType.DbObject || node.IsPlaceholder) continue;
            if (node.DatabaseObjectType is not (DatabaseObjectType.Table or DatabaseObjectType.View
                or DatabaseObjectType.Procedure or DatabaseObjectType.Function or DatabaseObjectType.Sequence)) continue;

            all.Add(node);
            string database = node.DatabaseName ?? string.Empty;
            if (!groups.TryGetValue(database, out var list))
                groups[database] = list = new List<DbObjectTreeNode>();
            list.Add(node);
        }

        all.Sort(CompareByName);
        var byDatabase = new Dictionary<string, DbObjectTreeNode[]>(
            groups.Count, caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var (database, list) in groups)
        {
            list.Sort(CompareByName);
            byDatabase[database] = list.ToArray();
        }

        return new SqlCompletionCatalog(connection, caseSensitive, all.ToArray(), byDatabase);
    }

    /// <summary>获取指定数据库的候选对象（已按名称排序）；databaseName 为空时回退到连接默认数据库，默认数据库也为空时返回全部对象。</summary>
    public IReadOnlyList<DbObjectTreeNode> Objects(string? databaseName)
    {
        string? database = string.IsNullOrWhiteSpace(databaseName) ? _connection.Connection?.Database : databaseName;
        if (string.IsNullOrWhiteSpace(database)) return _allObjects;
        return _objectsByDatabase.TryGetValue(database, out var objects)
            ? objects : Array.Empty<DbObjectTreeNode>();
    }

    /// <summary>在目录中定位 FROM/JOIN 引用的物理表；重名（无法消歧）时返回 null。</summary>
    public DbObjectTreeNode? ResolveTable(string? database, SqlCompletionTable table, DatabaseType databaseType)
    {
        if (string.IsNullOrEmpty(table.Name)) return null;
        string? targetDatabase = table.Database is null ? database : SqlCompletion.Unquote(table.Database);
        string? schema = table.Schema;
        if (databaseType == DatabaseType.MySql && schema is not null)
        {
            if (table.Database is not null) return null;
            targetDatabase = SqlCompletion.Unquote(schema);
            schema = null;
        }
        if (table.Database is not null && databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES)
        {
            var current = string.IsNullOrWhiteSpace(database) ? _connection.Connection?.Database : database;
            if (!string.Equals(current, targetDatabase, StringComparison.Ordinal)) return null;
        }

        DbObjectTreeNode? match = null;
        foreach (var node in Objects(targetDatabase))
        {
            if (node.DatabaseObjectType is not (DatabaseObjectType.Table or DatabaseObjectType.View)) continue;
            if (!SqlCompletion.IdentifierEquals(node.Name, table.Name, databaseType)) continue;
            if (schema is not null && !SqlCompletion.IdentifierEquals(node.Schema, schema, databaseType)) continue;
            if (match is not null) return null;
            match = node;
        }
        return match;
    }

    /// <summary>点号后按别名/表名解析表节点，复用目录内的快速查找。</summary>
    public DbObjectTreeNode? TableAtDot(string? database, SqlCompletionContext context, DatabaseType databaseType)
    {
        var parts = context.Qualifiers;
        if (!context.AfterDot || parts.Count is 0 or > 3 || context.ExpectsTable) return null;
        if (parts.Count == 1)
        {
            var reference = context.Tables.Where(t => SqlCompletion.AliasEquals(t.Alias ?? t.Name, parts[0], databaseType)).ToArray();
            if (reference.Length > 0) return reference.Length == 1 ? ResolveTable(database, reference[0], databaseType) : null;
            if (context.Tables.Count > 0) return null;
        }
        return ResolveTable(database,
            new(parts[^1], parts.Count >= 2 ? parts[^2] : null, parts.Count == 3 ? parts[0] : null, null),
            databaseType);
    }

    private static int CompareByName(DbObjectTreeNode left, DbObjectTreeNode right)
        => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);

    private static IEnumerable<DbObjectTreeNode> Descendants(DbObjectTreeNode node)
    {
        foreach (var child in node.Children)
        {
            yield return child;
            if (child.Children.Count > 0)
            {
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
    }
}

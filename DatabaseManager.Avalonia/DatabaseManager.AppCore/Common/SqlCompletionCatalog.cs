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
    private readonly DbObjectTreeNode[] _allObjects;
    private readonly Dictionary<string, DbObjectTreeNode[]> _objectsByDatabase;
    private readonly Dictionary<(string Database,string? Schema,DatabaseType Type),bool> _completedScopes = new();

    private SqlCompletionCatalog(DbObjectTreeNode connection,
        DbObjectTreeNode[] allObjects, Dictionary<string, DbObjectTreeNode[]> objectsByDatabase)
    {
        _connection = connection;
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

        return new SqlCompletionCatalog(connection, all.ToArray(), byDatabase);
    }

    /// <summary>获取指定数据库的候选对象（已按名称排序）；databaseName 为空时回退到连接默认数据库，默认数据库也为空时返回全部对象。</summary>
    public IReadOnlyList<DbObjectTreeNode> Objects(string? databaseName)
    {
        string? database = string.IsNullOrWhiteSpace(databaseName) ? _connection.Connection?.Database : databaseName;
        if (string.IsNullOrWhiteSpace(database)) return _allObjects;
        return _objectsByDatabase.TryGetValue(database, out var objects)
            ? objects : Array.Empty<DbObjectTreeNode>();
    }

    /// <summary>Real database trees may contain unexpanded Schema/type folders.
    /// A direct list of already loaded objects (used by independent editor fixtures) is complete for its known entries.</summary>
    public bool IsScopeComplete(string database, string? schema, DatabaseType type)
    {
        var key=(database,schema,type);
        if(_completedScopes.TryGetValue(key,out var result))return result;
        return _completedScopes[key]=ReadScopeComplete(database,schema,type);
    }

    private bool ReadScopeComplete(string database,string? schema,DatabaseType type)
    {
        // Metadata completeness only depends on directory levels, never on
        // individual tables, columns, indexes or other leaf descendants.
        static IEnumerable<DbObjectTreeNode> Directories(DbObjectTreeNode node)
        {
            foreach(var child in node.Children)
            {
                if(child.NodeType is not (DbObjectTreeNodeType.Database or DbObjectTreeNodeType.Schema or DbObjectTreeNodeType.Folder))continue;
                yield return child;
                if(child.DatabaseObjectType is DatabaseObjectType.Table or DatabaseObjectType.View)continue;
                foreach(var nested in Directories(child))yield return nested;
            }
        }
        var databases=Directories(_connection).Where(n=>n.NodeType==DbObjectTreeNodeType.Database).ToArray();
        if(databases.Length==0)return true;
        var comparison=type is DatabaseType.Postgres or DatabaseType.KingbaseES?StringComparison.Ordinal:StringComparison.OrdinalIgnoreCase;
        var db=databases.FirstOrDefault(n=>string.Equals(n.DatabaseName??n.Name,database,comparison));
        if(db is null || !db.IsLoaded)return false;
        var scopes=Directories(db).Where(n=>n.NodeType==DbObjectTreeNodeType.Schema).ToArray();
        if(schema is not null)
        {
            var matches=scopes.Where(n=>string.Equals(n.Schema??n.Name,schema,comparison)).ToArray();
            if(matches.Length>0 && matches.Any(n=>!n.IsLoaded))return false;
        }
        else if(scopes.Any(n=>!n.IsLoaded)) return false;
        var folders=Directories(db).Where(n=>n.NodeType==DbObjectTreeNodeType.Folder &&
            n.DatabaseObjectType is DatabaseObjectType.Table or DatabaseObjectType.View &&
            (schema is null || string.Equals(n.Schema,schema,comparison))).ToArray();
        return folders.Length>0 && folders.All(n=>n.IsLoaded);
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
        if (!context.AfterDot || parts.Count is 0 or > 3 || context.ExpectsTable||context.TargetColumnsOnly) return null;
        if (parts.Count == 1)
        {
            var reference=SqlCompletion.ReferencesForQualifier(context,parts[0],databaseType);
            if(reference.Count>0)return reference.Count==1?ResolveTable(database,reference[0],databaseType):null;
            if(context.Tables.Count>0||context.OuterScopes?.Count>0||context.RestrictUnboundQualifier)return null;
        }
        var physical=new SqlCompletionTable(parts[^1],parts.Count>=2?parts[^2]:null,parts.Count==3?parts[0]:null,null);
        return SqlCompletion.QualifiedSourceVisible(context,physical,database,_connection.Connection?.Database,databaseType)
            ?ResolveTable(database,physical,databaseType):null;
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

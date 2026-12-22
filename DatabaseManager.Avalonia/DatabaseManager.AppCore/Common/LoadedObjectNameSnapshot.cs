using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Common;

/// <summary>
/// 对象树中已物化（可展示）的表、视图、例程与列名快照。
/// 供 SQL 编辑器动态着色和补全缓存共享，多编辑器通知时只遍历一次对象树。
/// </summary>
public sealed class LoadedObjectNameSnapshot
{
    public static LoadedObjectNameSnapshot Empty { get; } = new();

    public HashSet<string> ObjectNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ColumnNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>从连接节点收集已加载子树中的对象名与列名；connection 为空时返回空快照。</summary>
    public static LoadedObjectNameSnapshot Build(DbObjectTreeNode? connection)
    {
        if (connection is null) return Empty;

        var snapshot = new LoadedObjectNameSnapshot();
        foreach (var node in EnumerateLoadedDescendants(connection))
        {
            if (node.IsPlaceholder || string.IsNullOrWhiteSpace(node.Name)) continue;

            if (node.DatabaseObjectType is DatabaseObjectType.Table
                or DatabaseObjectType.View
                or DatabaseObjectType.Procedure
                or DatabaseObjectType.Function
                or DatabaseObjectType.Sequence)
            {
                snapshot.ObjectNames.Add(node.Name);
            }
            else if (node.DatabaseObjectType == DatabaseObjectType.Column)
            {
                snapshot.ColumnNames.Add(node.Name);
            }
        }
        return snapshot;
    }

    private static IEnumerable<DbObjectTreeNode> EnumerateLoadedDescendants(DbObjectTreeNode node)
    {
        // 仅访问已展开或已物化子级的子树（懒加载语义：未展开对象不参与着色/补全）。
        foreach (var child in node.Children)
        {
            yield return child;
            if (child.HasLoadedChildren)
            {
                foreach (var descendant in EnumerateLoadedDescendants(child))
                    yield return descendant;
            }
        }
    }
}

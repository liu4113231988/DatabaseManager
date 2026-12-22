using System.Collections.Specialized;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 对象树就地过滤性能与范围回归检查：仅已加载且已展开的分支参与过滤、
/// 过滤后只暴露匹配分支、批量子节点更新只通知一次、不自动展开或懒加载，
/// 清除过滤精确恢复显示状态且不改动展开状态。
/// </summary>
internal static class ObjectTreeFilterPerformanceChecks
{
    public static void Run()
    {
        var range = new RangeObservableCollection<int>();
        int rangeNotifications = 0;
        range.CollectionChanged += (_, e) =>
        {
            rangeNotifications++;
            Check(e.Action == NotifyCollectionChangedAction.Reset, "AddRange must emit a single Reset notification.");
        };
        range.AddRange(new[] { 1, 2, 3, 4, 5 });
        Check(rangeNotifications == 1 && range.Count == 5, "AddRange must apply all items in one notification.");

        var vm = new ObjectsExplorerViewModel(null!);
        var connection = Node("conn", DbObjectTreeNodeType.Connection, isLoaded: true);
        var database = Node("app_db", DbObjectTreeNodeType.Database, isLoaded: true);
        var otherDatabase = Node("unopened_db", DbObjectTreeNodeType.Database);
        var schema = Node("public", DbObjectTreeNodeType.Schema);
        var tables = Node("Tables", DbObjectTreeNodeType.Folder, isLoaded: true);
        var views = Node("Views", DbObjectTreeNodeType.Folder);
        var unloadedFolder = Node("UserProcedures", DbObjectTreeNodeType.Folder);

        views.AddChild(new DbObjectTreeNode { Name = "_Placeholder_", IsPlaceholder = true });
        unloadedFolder.AddChild(new DbObjectTreeNode { Name = "_Placeholder_", IsPlaceholder = true });
        connection.AddChildren([database, otherDatabase]);
        database.AddChildren([schema]);
        schema.AddChildren([tables, views, unloadedFolder]);

        var tableNodes = new List<DbObjectTreeNode>();
        var viewNodes = new List<DbObjectTreeNode>();
        for (int i = 0; i < 400; i++)
        {
            tableNodes.Add(Node($"order_{i}", DbObjectTreeNodeType.DbObject));
            viewNodes.Add(Node($"v_report_{i}", DbObjectTreeNodeType.DbObject));
        }
        var matchedTable = Node("user_table", DbObjectTreeNodeType.DbObject);
        var matchedView = Node("v_user_view", DbObjectTreeNodeType.DbObject);
        tableNodes.Add(matchedTable);
        viewNodes.Add(matchedView);
        tables.AddChildren(tableNodes);
        views.AddChildren(viewNodes);

        // 进入过滤前：连接、库、Schema、Tables 已展开；Views 未打开，unloadedFolder 已展开但子级未加载，otherDatabase 未打开。
        connection.IsExpanded = true;
        database.IsExpanded = true;
        schema.IsExpanded = true;
        tables.IsExpanded = true;
        views.IsExpanded = false;
        unloadedFolder.IsExpanded = true;
        otherDatabase.IsExpanded = false;

        vm.RootNodes.ReplaceRange([connection]);

        int collectionNotifications = 0;
        connection.Children.CollectionChanged += (_, e) =>
        {
            collectionNotifications++;
            Check(e.Action == NotifyCollectionChangedAction.Reset, "ReplaceChildren must emit a single Reset notification.");
        };
        connection.ReplaceChildren([database, otherDatabase]);
        Check(collectionNotifications == 1, "Batch child replacement must notify once.");

        int propertyNotifications = 0;
        bool filteringDuringNotification = false;
        void Observe(DbObjectTreeNode node)
        {
            node.PropertyChanged += (_, _) =>
            {
                propertyNotifications++;
                if (vm.IsFiltering)
                    filteringDuringNotification = true;
            };
            foreach (var child in node.Children)
                Observe(child);
        }
        Observe(connection);

        vm.ApplyTreeFilter("user");
        Check(!vm.IsFiltering, "IsFiltering must be restored after filtering completes.");
        Check(filteringDuringNotification, "Property changes during filtering must be guarded by IsFiltering.");
        Check(connection.DisplayChildren.Count == 1 && ReferenceEquals(connection.DisplayChildren[0], database),
            "Filter must expose only the opened matching branch in DisplayChildren.");
        Check(tables.DisplayChildren.Count == 1 && ReferenceEquals(tables.DisplayChildren[0], matchedTable),
            "Filter must reduce a large folder to its matching child.");
        Check(matchedTable.IsVisible && !tableNodes[0].IsVisible,
            "Filter must keep IsVisible consistent with matching state.");
        Check(views.FilteredChildren is null && !views.IsExpanded && matchedView.IsVisible
              && unloadedFolder.FilteredChildren is null && otherDatabase.FilteredChildren is null,
            "Unopened or unloaded branches must not participate in filtering or be auto-expanded.");
        Check(propertyNotifications > 0, "Filter must report visibility changes.");

        int notificationsAfterRepeat = propertyNotifications;
        vm.ApplyTreeFilter("user");
        Check(propertyNotifications == notificationsAfterRepeat, "Repeated identical keyword must not recompute or notify.");

        // 用户手动展开并加载 Views：新打开的分支才参与当前过滤。
        views.IsExpanded = true;
        views.ReplaceChildren(viewNodes);
        views.IsLoaded = true;
        vm.NotifyNodeExpanded(views);
        Check(!vm.IsFiltering, "IsFiltering must be restored after re-filtering.");
        Check(views.DisplayChildren.Count == 1 && ReferenceEquals(views.DisplayChildren[0], matchedView)
              && !viewNodes[0].IsVisible,
            "Newly opened and loaded branch must participate in the active filter.");
        Check(tables.DisplayChildren.Count == 1 && ReferenceEquals(tables.DisplayChildren[0], matchedTable),
            "Re-filtering must preserve the active filter on other opened branches.");

        // 用户折叠已参与筛选的分支：该分支必须立即移出当前筛选范围。
        views.IsExpanded = false;
        vm.NotifyNodeCollapsed(views);
        Check(!vm.IsFiltering && schema.DisplayChildren.Count == 1 && ReferenceEquals(schema.DisplayChildren[0], tables)
              && tables.DisplayChildren.Count == 1 && ReferenceEquals(tables.DisplayChildren[0], matchedTable),
            "Collapsing an opened branch must remove it from the active filter scope.");
        views.IsExpanded = true;
        vm.NotifyNodeExpanded(views);
        Check(schema.DisplayChildren.Count == 2 && views.DisplayChildren.Count == 1,
            "Re-expanding a branch must restore it to the active filter scope.");

        vm.ClearTreeFilter();
        Check(!vm.IsFiltering, "IsFiltering must be restored after clearing the filter.");
        Check(views.IsExpanded && unloadedFolder.IsExpanded && connection.IsExpanded
              && database.IsExpanded && schema.IsExpanded && tables.IsExpanded,
            "Clearing filter must not alter expansion state.");
        Check(tables.FilteredChildren is null && views.FilteredChildren is null
              && tables.DisplayChildren.SequenceEqual(tables.Children)
              && views.DisplayChildren.SequenceEqual(views.Children)
              && tableNodes.All(n => n.IsVisible && n.FilteredChildren is null)
              && viewNodes.All(n => n.IsVisible && n.FilteredChildren is null),
            "Clearing filter must restore all children and visibility.");

        Console.WriteLine("Object tree filter performance checks passed: opened-only scope, branch-only view, guarded expansion, batch updates.");
    }

    private static DbObjectTreeNode Node(string name, DbObjectTreeNodeType type, bool isLoaded = false)
        => new() { Name = name, Text = name, NodeType = type, IsLoaded = isLoaded };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

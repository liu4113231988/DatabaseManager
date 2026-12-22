using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 对象浏览器 ViewModel（AppCore 层）。
/// 完整对象浏览：连接 → 数据库 → Schema → 类型文件夹 → 对象 → 表/视图子对象，支持按需懒加载。
/// </summary>
public partial class ObjectsExplorerViewModel : ViewModelBase
{
    private readonly IDbSchemaService _schemaService;

    /// <summary>对象树根节点集合。</summary>
    public RangeObservableCollection<DbObjectTreeNode> RootNodes { get; } = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public ObjectsExplorerViewModel(IDbSchemaService schemaService)
    {
        _schemaService = schemaService;
    }

    /// <summary>当前已建立连接的连接名称集合（用于区分各连接节点的连接状态）。</summary>
    private readonly HashSet<string> _activeConnections = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>加载全部已保存连接为对象树根节点。配置了分组的连接归入「📁 分组」文件夹节点，其余平铺展示。</summary>
    public void LoadConnections(IEnumerable<ConnectionItem>? connections)
    {
        // 增量更新：复用已有连接节点，避免重建导致 TreeView 展开状态被重置（整棵树折叠）。
        if (connections is null)
            return;

        var newList = connections.ToList();
        bool hasAnyGroup = newList.Any(c => !string.IsNullOrWhiteSpace(c.Group));

        // 1) 建立旧节点索引（按连接名，不区分大小写）
        var existingMap = new Dictionary<string, DbObjectTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in RootNodes.SelectMany(n => n.NodeType == DbObjectTreeNodeType.Connection ? new[] { n } : n.Children.AsEnumerable()))
        {
            if (n.NodeType == DbObjectTreeNodeType.Connection && !string.IsNullOrEmpty(n.Name))
            {
                existingMap[n.Name] = n;
            }
        }

        // 2) 同步 active 集合（以复用后的节点状态为准）
        _activeConnections.Clear();
        foreach (var kv in existingMap)
        {
            if (kv.Value.IsConnectionActive)
            {
                _activeConnections.Add(kv.Key);
            }
        }

        // 3) 按新列表顺序重建 RootNodes（复用旧节点，新增则创建）；
        //    启用分组时：分组连接挂到「📁 分组」节点下，未分组连接保持平铺在前。
        RootNodes.Clear();

        var groupNodes = new Dictionary<string, DbObjectTreeNode>(StringComparer.OrdinalIgnoreCase);

        DbObjectTreeNode GetGroupNode(string group)
        {
            if (!groupNodes.TryGetValue(group, out var folder))
            {
                folder = new DbObjectTreeNode
                {
                    Name = group,
                    Text = $"📁 {group}",
                    NodeType = DbObjectTreeNodeType.Folder,
                };
                groupNodes[group] = folder;
                RootNodes.Add(folder);
            }

            return folder;
        }

        foreach (var item in newList)
        {
            if (existingMap.TryGetValue(item.Name, out var existing))
            {
                // 连接相关属性被修改：断开连接并折叠节点（下次展开时按新属性重新连接）；
                // 未修改：保留 Children / IsLoaded / IsExpanded 等状态，RootNodes 重建容器后
                // 由 TreeViewItem.IsExpanded 与节点 IsExpanded 的双向绑定恢复展开状态。
                if (existing.Connection is { } old && !old.HasSameExecutionTarget(item))
                {
                    Disconnect(existing);
                    existing.IsExpanded = false;
                }

                existing.Connection = item;
                existing.Text = item.Name;
                existing.ColorTag = item.ColorTag;
                existing.IsConnectionActive = _activeConnections.Contains(item.Name);
                AttachConnectionNode(existing, item, hasAnyGroup, GetGroupNode);
                existingMap.Remove(item.Name);
            }
            else
            {
                // 新增连接
                var node = new DbObjectTreeNode
                {
                    Name = item.Name,
                    Text = item.Name,
                    NodeType = DbObjectTreeNodeType.Connection,
                    Connection = item,
                    DatabaseObjectType = DatabaseObjectType.None,
                    ColorTag = item.ColorTag,
                    IsConnectionActive = _activeConnections.Contains(item.Name),
                };
                AttachConnectionNode(node, item, hasAnyGroup, GetGroupNode);
            }
        }

        // 4) 旧列表中剩下的是已被删除的连接，从 active 集合中清理
        foreach (var kv in existingMap)
        {
            Disconnect(kv.Value);
        }
    }

    /// <summary>建立指定连接并加载其对象树（连接节点展开浏览）。加载中再次触发可经节点 LoadCts 取消。</summary>
    public async Task ConnectAsync(DbObjectTreeNode connectionNode)
    {
        if (connectionNode is null || connectionNode.NodeType != DbObjectTreeNodeType.Connection)
            return;

        var connection = connectionNode.Connection;
        if (connection is null)
            return;

        ClearPrefetchCache(connection.Name);
        IsLoading = true;
        connectionNode.IsLoading = true;
        StatusMessage = $"正在连接 {connection.Name}...";

        // 取消并替换旧加载，避免旧 CTS 泄漏；旧任务的 finally 负责释放自己的实例。
        connectionNode.LoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        connectionNode.LoadCts = cts;

        try
        {
            var nodes = await _schemaService.GetObjectTreeAsync(connection.Name, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            // 已被新的加载或断开取代时，不再回写旧结果。
            if (!ReferenceEquals(connectionNode.LoadCts, cts))
                return;

            var connectionChildren = new List<DbObjectTreeNode>(nodes);
            connectionChildren.AddRange(DbPrincipalCatalog.CreateFolders(connection));
            connectionChildren.AddRange(DbAdminCatalog.CreateFolders(connection, null));
            connectionNode.ReplaceChildren(connectionChildren);

            connectionNode.IsConnectionActive = true;
            connectionNode.IsLoaded = true;
            _activeConnections.Add(connection.Name);
            ClearPrefetchCache(connection.Name);

            // 过滤激活时，重连后的新节点默认可见，需按当前关键字重新应用过滤。
            ReapplyFilterIfActive();

            StatusMessage = nodes.Count == 0 ? $"已连接 {connection.Name}，暂无数据库。" : $"已连接 {connection.Name}，加载 {nodes.Count} 个数据库。";
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(connectionNode.LoadCts, cts))
            {
                connectionNode.IsConnectionActive = false;
                StatusMessage = $"连接 {connection.Name} 已取消。";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(connectionNode.LoadCts, cts))
            {
                connectionNode.IsConnectionActive = false;
                StatusMessage = $"连接失败：{ex.Message}";
            }
            throw;
        }
        finally
        {
            if (ReferenceEquals(connectionNode.LoadCts, cts))
            {
                connectionNode.LoadCts = null;
                connectionNode.IsLoading = false;
                IsLoading = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>断开指定连接节点，卸载其对象树。</summary>
    public void Disconnect(DbObjectTreeNode connectionNode)
    {
        if (connectionNode is null || connectionNode.NodeType != DbObjectTreeNodeType.Connection)
            return;

        var name = connectionNode.Name;
        // 先取消进行中的加载，避免断开后旧结果仍回写到节点。
        connectionNode.LoadCts?.Cancel();
        connectionNode.LoadCts = null;
        connectionNode.IsLoading = false;
        connectionNode.ClearChildren();
        connectionNode.IsConnectionActive = false;
        connectionNode.IsLoaded = false;
        _activeConnections.Remove(name);
        ClearPrefetchCache(name);
    }

    /// <summary>把连接节点挂到根集合或所属分组节点下（启用分组且有分组名时归组）。</summary>
    private void AttachConnectionNode(
        DbObjectTreeNode node,
        ConnectionItem item,
        bool hasAnyGroup,
        Func<string, DbObjectTreeNode> getGroupNode)
    {
        if (hasAnyGroup && !string.IsNullOrWhiteSpace(item.Group))
        {
            getGroupNode(item.Group.Trim()).AddChild(node);
        }
        else
        {
            node.Parent = null;
            RootNodes.Add(node);
        }
    }

    /// <summary>判断指定连接是否已连接。</summary>
    public bool IsConnected(string connectionName)
        => _activeConnections.Contains(connectionName);

    /// <summary>根据连接名查找连接根节点（含分组文件夹内的连接节点）。</summary>
    public DbObjectTreeNode? FindConnectionNode(string connectionName)
    {
        foreach (var node in RootNodes)
        {
            if (node.NodeType == DbObjectTreeNodeType.Connection
                && string.Equals(node.Name, connectionName, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            foreach (var child in node.Children)
            {
                if (child.NodeType == DbObjectTreeNodeType.Connection
                    && string.Equals(child.Name, connectionName, StringComparison.OrdinalIgnoreCase))
                {
                    return child;
                }
            }
        }

        return null;
    }

    /// <summary>加载指定连接下的对象树（兼容旧调用，加载到对应连接节点下）。</summary>
    public async Task LoadAsync(string connectionName)
    {
        if (string.IsNullOrWhiteSpace(connectionName))
            return;

        // 若已存在对应连接节点则连接之；否则仍走旧逻辑直接加载到根。
        var connNode = FindConnectionNode(connectionName);
        if (connNode is not null)
        {
            await ConnectAsync(connNode);
            return;
        }

        IsLoading = true;
        StatusMessage = $"正在加载 {connectionName} 的对象树...";

        try
        {
            var nodes = await _schemaService.GetObjectTreeAsync(connectionName);
            RootNodes.ReplaceRange(nodes);
            ReapplyFilterIfActive();
            StatusMessage = nodes.Count == 0 ? "该连接下暂无数据库。" : $"已加载 {nodes.Count} 个数据库。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载失败：{ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(string Database, string? Schema, DatabaseObjectType Type), Lazy<Task<IReadOnlyList<DbObjectTreeNode>>>>> _prefetchRequests =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>预取查询的并发上限（避免展开文件夹时对服务器形成连接风暴）。</summary>
    private static readonly SemaphoreSlim PrefetchGate = new(4);

    /// <summary>按需加载数据库下的 Schema 或类型文件夹，避免跨数据库引擎首次连接时建立额外连接。</summary>
    public async Task LoadDatabaseChildrenAsync(DbObjectTreeNode databaseNode, string connectionName)
    {
        if (databaseNode is null || databaseNode.IsLoaded || databaseNode.NodeType != DbObjectTreeNodeType.Database)
            return;

        databaseNode.IsLoading = true;
        databaseNode.LoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        databaseNode.LoadCts = cts;

        try
        {
            var nodes = await _schemaService.GetDatabaseChildrenAsync(
                connectionName,
                databaseNode.Name,
                cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(databaseNode.LoadCts, cts)) return;

            databaseNode.ReplaceChildren(nodes);
            databaseNode.IsLoaded = true;
            ReapplyFilterIfActive();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(databaseNode.LoadCts, cts))
            {
                databaseNode.ReplaceChildren([new DbObjectTreeNode
                {
                    Name = "_Cancelled_",
                    Text = "（已取消加载，再次展开可重试）",
                    NodeType = DbObjectTreeNodeType.Folder,
                    IsPlaceholder = true,
                    IsLoaded = true,
                }]);
                StatusMessage = $"加载数据库 {databaseNode.Name} 已取消。";
            }
        }
        finally
        {
            if (ReferenceEquals(databaseNode.LoadCts, cts))
            {
                databaseNode.LoadCts = null;
                databaseNode.IsLoading = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>按需展开：一次性全量加载某类型文件夹下的具体对象（表/视图/存储过程等，不再分页）。
    /// 加载完成后并行预取同 Schema 下其余类型文件夹（放入缓存，展开时零等待）。加载中再次双击可取消。</summary>
    public async Task LoadFolderChildrenAsync(DbObjectTreeNode folderNode, string connectionName)
    {
        if (folderNode is null || folderNode.IsLoaded || folderNode.IsLoading)
            return;

        if (folderNode.NodeType != DbObjectTreeNodeType.Folder)
            return;

        var databaseNode = FindAncestor(folderNode, DbObjectTreeNodeType.Database);
        var schemaNode = FindAncestor(folderNode, DbObjectTreeNodeType.Schema);
        string databaseName = databaseNode?.Name ?? folderNode.DatabaseName ?? string.Empty;
        string? schema = schemaNode?.Name ?? folderNode.Schema;

        folderNode.IsLoading = true;
        folderNode.LoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        folderNode.LoadCts = cts;

        try
        {
            var requests = _prefetchRequests.GetOrAdd(connectionName, _ => new());
            var key = (databaseName, schema, folderNode.DatabaseObjectType);
            var request = requests.GetOrAdd(key, _ => CreateObjectRequest(connectionName, databaseName, schema, folderNode.DatabaseObjectType, cts.Token));
            var nodes = await request.Value.WaitAsync(cts.Token);
            requests.TryRemove(key, out _);
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(folderNode.LoadCts, cts)
                || !_prefetchRequests.TryGetValue(connectionName, out var current) || !ReferenceEquals(current, requests))
                return;

            FillFolder(folderNode, nodes);
            ReapplyFilterIfActive();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(folderNode.LoadCts, cts))
            {
                ClearPrefetchCache(connectionName);
                folderNode.ReplaceChildren([new DbObjectTreeNode
                {
                    Name = "_Cancelled_",
                    Text = "（已取消加载，再次展开可重试）",
                    NodeType = DbObjectTreeNodeType.Folder,
                    IsPlaceholder = true,
                    IsLoaded = true,
                }]);
                folderNode.IsLoaded = false;
                StatusMessage = $"加载 {folderNode.Name} 已取消。";
            }
            return;
        }
        catch
        {
            ClearPrefetchCache(connectionName);
            throw;
        }
        finally
        {
            if (ReferenceEquals(folderNode.LoadCts, cts))
            {
                folderNode.LoadCts = null;
                folderNode.IsLoading = false;
            }
            cts.Dispose();
        }

        // 主文件夹就绪后，后台并行预取同层其余类型文件夹。
        PrefetchSiblingFoldersAsync(folderNode, connectionName, databaseName, schema);
    }

    /// <summary>按需加载安全主体，单独处理目录权限、取消和重试。</summary>
    public async Task LoadPrincipalFolderAsync(DbObjectTreeNode folder)
    {
        if (folder.NodeType != DbObjectTreeNodeType.PrincipalFolder || folder.IsPlaceholder || folder.IsLoading || folder.IsLoaded
            || folder.FindConnectionNode() is not { IsConnectionActive: true } connection)
            return;

        using var cancellation = new CancellationTokenSource();
        folder.LoadCts = cancellation;
        folder.IsLoading = true;
        try
        {
            var nodes = await _schemaService.GetPrincipalNodesAsync(connection.Name, folder.PrincipalKind, folder.DatabaseName, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (folder.FindConnectionNode() == connection)
                FillFolder(folder, nodes);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetMessage("已取消，重新展开或按 F5 重试");
        }
        catch (Exception)
        {
            SetMessage("读取失败，请检查连接或目录权限，按 F5 重试");
        }
        finally
        {
            folder.LoadCts = null;
            folder.IsLoading = false;
            ReapplyFilterIfActive();
        }

        void SetMessage(string message)
        {
            folder.ReplaceChildren([new DbObjectTreeNode { Text = message, IsPlaceholder = true, IsLoaded = true }]);
        }
    }

    /// <summary>按需加载管理型只读目录（扩展/表空间/分区方案/分区函数）。</summary>
    public async Task LoadCatalogFolderAsync(DbObjectTreeNode folder)
    {
        if (folder.NodeType != DbObjectTreeNodeType.CatalogFolder || folder.IsPlaceholder || folder.IsLoading || folder.IsLoaded
            || folder.FindConnectionNode() is not { IsConnectionActive: true } connection)
            return;

        using var cancellation = new CancellationTokenSource();
        folder.LoadCts = cancellation;
        folder.IsLoading = true;
        try
        {
            var nodes = await _schemaService.GetCatalogNodesAsync(
                connection.Name, folder.CatalogKind, folder.DatabaseName, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (folder.FindConnectionNode() == connection)
                FillFolder(folder, nodes);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetMessage("已取消，重新展开或按 F5 重试");
        }
        catch (Exception ex)
        {
            SetMessage($"读取失败，按 F5 重试：{ex.Message}");
        }
        finally
        {
            folder.LoadCts = null;
            folder.IsLoading = false;
            ReapplyFilterIfActive();
        }

        void SetMessage(string message)
        {
            folder.ReplaceChildren([new DbObjectTreeNode { Text = message, IsPlaceholder = true, IsLoaded = true }]);
        }
    }

    /// <summary>填充文件夹子节点：一次性全量加入（含空状态占位），只触发一次集合通知。</summary>
    private void FillFolder(DbObjectTreeNode folderNode, IReadOnlyList<DbObjectTreeNode> nodes)
    {
        if (nodes.Count == 0)
        {
            // 空状态：无对象时显示占位提示（而非空白），便于用户感知可“新建”
            folderNode.ReplaceChildren([new DbObjectTreeNode
            {
                Name = "_Empty_",
                Text = "（空）",
                NodeType = folderNode.NodeType,
                IsPlaceholder = true,
                IsLoaded = true,
            }]);
        }
        else
        {
            folderNode.ReplaceChildren(nodes);
        }

        folderNode.IsLoaded = true;
    }

    /// <summary>后台并行预取同层（同库同 Schema）其余未加载的类型文件夹，结果放入缓存供展开时命中。</summary>
    private void PrefetchSiblingFoldersAsync(DbObjectTreeNode folderNode, string connectionName, string databaseName, string? schema)
    {
        var parent = folderNode.Parent;
        if (parent is null)
            return;

        foreach (var sibling in parent.Children)
        {
            if (sibling == folderNode
                || sibling.NodeType != DbObjectTreeNodeType.Folder
                || sibling.IsLoaded
                || sibling.DatabaseObjectType == DatabaseObjectType.None)
            {
                continue;
            }

            var requests = _prefetchRequests.GetOrAdd(connectionName, _ => new());
            var key = (databaseName, schema, sibling.DatabaseObjectType);
            var request = requests.GetOrAdd(key, _ => CreateObjectRequest(connectionName, databaseName, schema, sibling.DatabaseObjectType));
            _ = ObservePrefetchAsync();

            async Task ObservePrefetchAsync()
            {
                try { await request.Value; }
                catch
                {
                    // 失败后允许正常展开重试。
                    requests.TryRemove(key, out _);
                }
            }
        }
    }

    private Lazy<Task<IReadOnlyList<DbObjectTreeNode>>> CreateObjectRequest(
        string connectionName, string databaseName, string? schema, DatabaseObjectType type, CancellationToken ct = default)
        => new(async () =>
        {
            await PrefetchGate.WaitAsync(ct);
            try { return await _schemaService.GetDbObjectNodesAsync(connectionName, databaseName, type, schema, ct); }
            finally { PrefetchGate.Release(); }
        });

    // 丢弃整个请求集合，旧请求即使完成也无法回写到新会话。
    public void ClearPrefetchCache(string connectionName) => _prefetchRequests.TryRemove(connectionName, out _);

    #region 就地过滤

    /// <summary>当前就地过滤关键字（null 表示未启用过滤）。</summary>
    private string? _filterKeyword;

    /// <summary>过滤期间被改写过视图的节点；用于精确恢复，避免清空过滤时全树遍历。</summary>
    private readonly List<DbObjectTreeNode> _filteredNodes = new();

    /// <summary>
    /// 是否正在执行就地过滤计算；UI 层据此抑制展开触发的懒加载，
    /// 使「未加载的子级不触发懒加载」的语义真正成立。
    /// </summary>
    public bool IsFiltering { get; private set; }

    /// <summary>
    /// 就地过滤：仅筛选已加载且已展开的分支；未加载或未打开的节点不参与匹配，
    /// 也不自动展开或触发懒加载。空关键字清除过滤并恢复原有显示。
    /// </summary>
    public void ApplyTreeFilter(string? keyword)
    {
        var normalized = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        if (normalized is null)
        {
            ClearTreeFilter();
            return;
        }

        // 关键字未变化时不重复遍历与通知（防抖回调、重复输入等情形）。
        if (string.Equals(_filterKeyword, normalized, StringComparison.Ordinal))
            return;

        _filterKeyword = normalized;
        RunFilter();
    }

    /// <summary>按当前关键字重算过滤范围（关键字不变也重算，供节点加载或展开后刷新）。</summary>
    private void RunFilter()
    {
        if (_filterKeyword is null)
            return;

        bool previousFiltering = IsFiltering;
        IsFiltering = true;
        int matchCount = 0;
        try
        {
            RestoreFilteredNodes();
            for (int i = 0; i < RootNodes.Count; i++)
            {
                ApplyFilterToNode(RootNodes[i], _filterKeyword, ref matchCount);
            }
        }
        finally
        {
            IsFiltering = previousFiltering;
        }

        StatusMessage = $"就地过滤「{_filterKeyword}」：{matchCount} 个匹配节点（仅筛选已加载且已展开的对象）。";
    }

    /// <summary>用户展开节点后刷新过滤范围，使新打开的分支参与当前关键字筛选。</summary>
    public void NotifyNodeExpanded(DbObjectTreeNode node)
    {
        if (_filterKeyword is null || node is null)
            return;

        node.IsExpanded = true;
        RunFilter();
    }

    /// <summary>用户折叠节点后刷新过滤范围，将已折叠的分支移出当前筛选范围。</summary>
    public void NotifyNodeCollapsed(DbObjectTreeNode node)
    {
        if (_filterKeyword is null || node is null)
            return;

        node.IsExpanded = false;
        RunFilter();
    }

    /// <summary>
    /// 计算单个过滤范围内的节点：容器必须已展开且子级已物化才参与匹配并向下递归；
    /// 具体对象在父级已打开的前提下即可参与匹配。未加载/未打开的节点保持原视图、不递归。
    /// </summary>
    private bool ApplyFilterToNode(DbObjectTreeNode node, string keyword, ref int matchCount)
    {
        bool openedAndLoaded = node.IsExpanded && node.HasLoadedChildren;
        if (node.IsContainerNode && !openedAndLoaded)
            return false;

        bool selfMatch = !string.IsNullOrEmpty(node.Name)
            && node.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        List<DbObjectTreeNode>? visibleChildren = null;
        bool childMatch = false;
        int excluded = 0;
        if (openedAndLoaded)
        {
            var children = node.Children;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                bool childVisible = !child.IsPlaceholder && ApplyFilterToNode(child, keyword, ref matchCount);
                if (childVisible)
                {
                    childMatch = true;
                    if (excluded > 0)
                        (visibleChildren ??= new List<DbObjectTreeNode>(children.Count)).Add(child);
                }
                else if (excluded++ == 0)
                {
                    // 首次遇到被过滤掉的子节点：补齐此前可见的子节点，后续只收集可见项。
                    visibleChildren = new List<DbObjectTreeNode>(children.Count);
                    for (int j = 0; j < i; j++)
                        visibleChildren.Add(children[j]);
                }
            }
        }

        bool visible = selfMatch || childMatch;
        _filteredNodes.Add(node);
        node.SetFilteredChildren(visibleChildren);
        node.IsVisible = visible;

        if (selfMatch)
        {
            matchCount++;
        }

        return visible;
    }

    /// <summary>清除就地过滤：恢复被过滤节点的原有子级视图与可见性，不改动展开状态。</summary>
    public void ClearTreeFilter()
    {
        if (_filterKeyword is null && _filteredNodes.Count == 0)
            return;

        _filterKeyword = null;
        bool previousFiltering = IsFiltering;
        IsFiltering = true;
        try
        {
            RestoreFilteredNodes();
        }
        finally
        {
            IsFiltering = previousFiltering;
        }
    }

    private void RestoreFilteredNodes()
    {
        if (_filteredNodes.Count == 0)
            return;

        foreach (var node in _filteredNodes)
        {
            node.SetFilteredChildren(null);
            node.IsVisible = true;
        }
        _filteredNodes.Clear();
    }

    /// <summary>过滤激活时，节点加载完成后重算过滤范围（新加载内容仍受已展开条件约束）。</summary>
    private void ReapplyFilterIfActive()
    {
        if (_filterKeyword is not null)
            RunFilter();
    }

    #endregion

    /// <summary>按需展开：加载表/视图的子类型文件夹下的具体子对象（列/索引/键/约束/触发器）。</summary>
    public async Task LoadTableChildFolderAsync(DbObjectTreeNode childFolder, string connectionName)
    {
        if (childFolder is null || childFolder.IsLoaded)
            return;

        if (childFolder.NodeType != DbObjectTreeNodeType.ChildFolder)
            return;

        // 找到所属表/视图节点。
        var tableNode = FindAncestor(childFolder, DbObjectTreeNodeType.DbObject);
        var tableOrView = tableNode?.DbObject;
        if (tableOrView is not (Table or View))
            return;

        var databaseNode = FindAncestor(childFolder, DbObjectTreeNodeType.Database);
        string databaseName = databaseNode?.Name ?? childFolder.DatabaseName ?? string.Empty;
        bool isForView = tableOrView is View;

        var childType = GetChildTypeByFolder(childFolder.Name);

        childFolder.IsLoading = true;
        childFolder.LoadCts?.Cancel();
        var cts = new CancellationTokenSource();
        childFolder.LoadCts = cts;

        try
        {
            var nodes = await _schemaService.GetTableChildNodesAsync(
                connectionName,
                databaseName,
                childType,
                tableOrView,
                isForView,
                cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(childFolder.LoadCts, cts)) return;

            var childNodes = new List<DbObjectTreeNode>(nodes);
            // 空状态：无子对象时显示占位
            if (childNodes.Count == 0)
            {
                childNodes.Add(new DbObjectTreeNode
                {
                    Name = "_Empty_",
                    Text = "（空）",
                    NodeType = DbObjectTreeNodeType.ChildFolder,
                    IsPlaceholder = true,
                    IsLoaded = true,
                });
            }
            childFolder.ReplaceChildren(childNodes);

            // 数量展示（如 Columns (3)）。
            childFolder.Text = nodes.Count > 0 ? $"{childFolder.Name} ({nodes.Count})" : childFolder.Name;
            childFolder.IsLoaded = true;
            ReapplyFilterIfActive();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(childFolder.LoadCts, cts))
            {
                childFolder.ClearChildren();
                StatusMessage = $"加载 {childFolder.Name} 已取消。";
            }
        }
        finally
        {
            if (ReferenceEquals(childFolder.LoadCts, cts))
            {
                childFolder.LoadCts = null;
                childFolder.IsLoading = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>向上查找指定类型的祖先节点。</summary>
    private static DbObjectTreeNode? FindAncestor(DbObjectTreeNode node, DbObjectTreeNodeType type)
    {
        var current = node.Parent;
        while (current is not null)
        {
            if (current.NodeType == type)
                return current;
            current = current.Parent;
        }
        return null;
    }

    private static DbObjectChildType GetChildTypeByFolder(string folderName)
        => folderName switch
        {
            "Columns" => DbObjectChildType.Column,
            "Triggers" => DbObjectChildType.Trigger,
            "Indexes" => DbObjectChildType.Index,
            "Keys" => DbObjectChildType.PrimaryKey,
            "Constraints" => DbObjectChildType.Constraint,
            _ => DbObjectChildType.None,
        };
}

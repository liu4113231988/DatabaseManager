using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 基于 <see cref="DbInterpreter"/> 的 Schema 服务实现。
/// 对象浏览功能：完整实现「连接 → 数据库 → Schema → 类型文件夹 → 对象 → 表/视图子对象」的懒加载层级。
/// </summary>
public class DefaultDbSchemaService : IDbSchemaService
{
    private readonly IDbConnectionService _connectionService;

    public DefaultDbSchemaService(IDbConnectionService connectionService)
    {
        _connectionService = connectionService;
    }

    public IReadOnlyList<string> GetSupportedDatabaseTypes()
        => Enum.GetValues<DatabaseType>()
               .Where(t => t != DatabaseType.Unknown)
               .Select(t => t.ToString())
               .ToList();

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetObjectTreeAsync(string connectionName, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return new List<DbObjectTreeNode>();

        // 创建解释器会同步建立 SSH 隧道（阻塞最长 15s），放到后台线程避免卡住 UI。
        var interpreter = await Task.Run(() => CreateCatalogInterpreter(connection), cancellationToken);

        List<Database> databases;
        List<DatabaseSchema>[] schemaLists;

        if (string.Equals(connection.DatabaseType, DatabaseTypeNames.SqlServer, StringComparison.OrdinalIgnoreCase)
            && interpreter is SqlServerInterpreter sqlServerInterpreter)
        {
            // SQL Server 优化：以同一条连接获取数据库列表，再通过 ChangeDatabase 枚举 schema。
            // 原实现为每个库创建独立解释器（连接串 Initial Catalog 不同 → 独立连接池），
            // 首次连接时所有池均为冷池，N 个库意味着 N 次物理 TCP+认证，多库实例下耗时显著。
            (databases, schemaLists) = await GetSchemasSingleConnectionAsync(sqlServerInterpreter, cancellationToken);
        }
        else
        {
            databases = (await WaitWithTokenAsync(interpreter.GetDatabasesAsync(), cancellationToken)).OrderBy(d => d.Name).ToList();

            if (RequiresDeferredSchemaDiscovery(connection.DatabaseType))
            {
                // PostgreSQL/KingbaseES 不能在同一连接内切换数据库；DuckDB 的 catalog 也不应
                // 被当成新的数据源打开。首次连接只显示数据库节点，展开时再读取目标 Schema。
                schemaLists = databases.Select(_ => new List<DatabaseSchema>()).ToArray();
            }
            else if (connection.DatabaseType is DatabaseTypeNames.Oracle or DatabaseTypeNames.DM)
            {
                // Oracle/DM 的数据库节点即当前登录用户 Schema，GetDatabasesAsync 已经取得该值，
                // 无需再次建立连接查询相同信息。
                schemaLists = databases.Select(db => new List<DatabaseSchema>
                {
                    new() { Name = db.Name, Schema = db.Name },
                }).ToArray();
            }
            else
            {
                // MySQL/SQLite 没有独立 Schema 层级；不需要为各数据库额外发起查询。
                schemaLists = databases.Select(_ => new List<DatabaseSchema>()).ToArray();
            }
        }

        var result = new List<DbObjectTreeNode>();

        for (int i = 0; i < databases.Count; i++)
        {
            var db = databases[i];
            var schemas = schemaLists[i];

            var dbNode = new DbObjectTreeNode
            {
                Name = db.Name,
                Text = db.Name,
                NodeType = DbObjectTreeNodeType.Database,
                DatabaseObjectType = DatabaseObjectType.None,
                DatabaseName = db.Name,
                DbObject = db,
            };

            if (RequiresDeferredSchemaDiscovery(connection.DatabaseType))
            {
                AddDatabasePlaceholder(dbNode);
            }
            else
            {
                AddDatabaseChildren(dbNode, connection, interpreter, schemas);
            }

            result.Add(dbNode);
        }

        return result;
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetDatabaseChildrenAsync(
        string connectionName,
        string databaseName,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return new List<DbObjectTreeNode>();

        var interpreter = string.Equals(connection.DatabaseType, DatabaseTypeNames.DuckDB, StringComparison.OrdinalIgnoreCase)
            ? CreateInterpreter(connection)
            : CreateInterpreter(connection, databaseName);
        var schemas = await TryGetSchemasAsync(connection, interpreter, databaseName, cancellationToken);
        var databaseNode = new DbObjectTreeNode
        {
            Name = databaseName,
            Text = databaseName,
            NodeType = DbObjectTreeNodeType.Database,
            DatabaseName = databaseName,
        };
        AddDatabaseChildren(databaseNode, connection, interpreter, schemas);
        return databaseNode.Children.ToList();
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetPrincipalNodesAsync(
        string connectionName, DbPrincipalKind kind, string? databaseName, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null || !DbPrincipalCatalog.CreateFolders(connection, databaseName).Any(folder => folder.PrincipalKind == kind))
            throw new InvalidOperationException("该连接上的安全主体目录不可用。");

        var interpreter = CreateInterpreter(connection, databaseName);
        var dbType = interpreter.DatabaseType;
        var sql = DbPrincipalCatalog.GetSql(dbType, kind, databaseName is not null);
        List<string?[]> rows;
        try
        {
            rows = await DefaultDbUserService.ExecuteReaderAsync(interpreter, sql, cancellationToken);
        }
        catch (System.Data.Common.DbException) when (dbType == DatabaseType.KingbaseES && !cancellationToken.IsCancellationRequested)
        {
            var fallback = DbPrincipalCatalog.GetSql(dbType, kind, databaseName is not null, kingbaseFallback: true);
            rows = await DefaultDbUserService.ExecuteReaderAsync(interpreter, fallback, cancellationToken);
        }

        return rows.Select(row => DbPrincipalCatalog.CreatePrincipalNode(
            row[0] ?? string.Empty, kind == DbPrincipalKind.Account ? row[1] : null, databaseName, kind)).ToArray();
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetCatalogNodesAsync(
        string connectionName, DbCatalogKind kind, string? databaseName, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null || !DbAdminCatalog.CreateFolders(connection, databaseName).Any(f => f.CatalogKind == kind))
            throw new InvalidOperationException("该连接上的管理目录不可用。");

        var (nodes, error) = await DbAdminCatalog.ReadAsync(connection, databaseName, kind, cancellationToken);
        if (error is not null)
            throw new InvalidOperationException(error);
        return nodes;
    }

    public async Task<bool> HasMultipleSchemasAsync(string connectionName, string databaseName, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return false;

        var interpreter = CreateInterpreter(connection, databaseName);
        var schemas = await TryGetSchemasAsync(connection, interpreter, databaseName, cancellationToken);
        return schemas.Count > 1;
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetSchemasAsync(string connectionName, string databaseName, CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return new List<DbObjectTreeNode>();

        var interpreter = CreateInterpreter(connection, databaseName);
        var schemas = await TryGetSchemasAsync(connection, interpreter, databaseName, cancellationToken);

        return schemas.OrderBy(s => s.Name)
                      .Select(s => new DbObjectTreeNode
                      {
                          Name = s.Name,
                          Text = s.Name,
                          NodeType = DbObjectTreeNodeType.Schema,
                          DatabaseName = databaseName,
                          Schema = s.Name,
                          DbObject = s,
                      })
                      .ToList<DbObjectTreeNode>();
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetDbObjectNodesAsync(
        string connectionName,
        string databaseName,
        DatabaseObjectType objectType,
        string? schema = null,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return new List<DbObjectTreeNode>();

        var interpreter = CreateInterpreter(connection, databaseName);

        var filter = new SchemaInfoFilter
        {
            Schema = schema,
            DatabaseObjectType = objectType,
        };

        List<DbObjectTreeNode> nodes = new();
        // 解释器层未全部透传取消令牌，这里保证取消时等待立即中断并观察被放弃任务的异常。
        switch (objectType)
        {
            case DatabaseObjectType.Table:
                var tables = await WaitWithTokenAsync(interpreter.GetTablesAsync(filter), cancellationToken);
                nodes.AddRange(tables.OrderBy(t => t.Name).Select(t => ToNode(t, databaseName, schema)));
                break;
            case DatabaseObjectType.View:
                var views = await WaitWithTokenAsync(interpreter.GetViewsAsync(filter), cancellationToken);
                nodes.AddRange(views.OrderBy(v => v.Name).Select(v => ToNode(v, databaseName, schema)));
                break;
            case DatabaseObjectType.Procedure:
                var procedures = await WaitWithTokenAsync(interpreter.GetProceduresAsync(filter), cancellationToken);
                nodes.AddRange(procedures.OrderBy(p => p.Name).Select(p => ToNode(p, databaseName, schema)));
                break;
            case DatabaseObjectType.Function:
                var functions = await WaitWithTokenAsync(interpreter.GetFunctionsAsync(filter), cancellationToken);
                nodes.AddRange(functions.OrderBy(f => f.Name).Select(f => ToNode(f, databaseName, schema)));
                break;
            case DatabaseObjectType.Sequence:
                var sequences = await WaitWithTokenAsync(interpreter.GetSequencesAsync(filter), cancellationToken);
                nodes.AddRange(sequences.OrderBy(s => s.Name).Select(s => ToNode(s, databaseName, schema)));
                break;
            case DatabaseObjectType.Type:
                var types = await WaitWithTokenAsync(interpreter.GetUserDefinedTypesAsync(filter), cancellationToken);
                nodes.AddRange(types.OrderBy(t => t.Name).Select(t => ToNode(t, databaseName, schema)));
                break;
            case DatabaseObjectType.Trigger:
                var triggers = await WaitWithTokenAsync(interpreter.GetTableTriggersAsync(filter), cancellationToken);
                nodes.AddRange(triggers.OrderBy(t => t.Name).Select(t => ToNode(t, databaseName, schema)));
                break;
        }

        return nodes;
    }

    private async Task<ConnectionItem> VerifyCompletionProfileAsync(ConnectionItem expected,string database,CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expected.Id)) throw new InvalidOperationException("未绑定补全连接。");
        var saved=await _connectionService.GetConnectionByIdAsync(expected.Id,ct);
        if(saved is null || !ScheduleConnectionBinding.Matches(saved,expected.Id,ScheduleConnectionBinding.Capture(expected)))
            throw new InvalidOperationException("补全连接已变更，请刷新连接。");
        if(string.IsNullOrWhiteSpace(database))throw new InvalidOperationException("补全数据库为空。");
        var dbType=ParseDatabaseType(saved.DatabaseType);
        // These connection builders currently trim their database names;
        // never silently connect completion to a different quoted catalog.
        if(dbType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.MySql or DatabaseType.SqlServer &&
            !string.Equals(database,database.Trim(),StringComparison.Ordinal))
            throw new InvalidOperationException("补全数据库名称包含连接驱动会裁剪的首尾空白。");
        if (string.IsNullOrWhiteSpace(database) || (ConnectionHelper.IsFileDatabase(dbType) && !string.Equals(saved.Database,database,StringComparison.Ordinal)))
            throw new InvalidOperationException("补全数据库与文件连接不匹配。");
        return saved.Clone();
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetCompletionObjectsAsync(ConnectionItem expected,string database,
        string? schema,string? name,CancellationToken cancellationToken=default)
    {
        var connection=await VerifyCompletionProfileAsync(expected,database,cancellationToken);
        var interpreter=CreateInterpreter(connection,database);
        interpreter.Option.AllowSqlServerDefaultDatabaseFallback=false;
        interpreter.Option.ThrowExceptionWhenErrorOccurs=true;
        interpreter.Option.MetadataCommandTimeoutSeconds=8;
        interpreter.Option.MetadataCancellationToken=cancellationToken;
        var filter=new SchemaInfoFilter
        {
            Strict=true,Schema=schema,DatabaseObjectType=DatabaseObjectType.Table,
            TableNames=name is null?null:[name]
        };
        var tables=await interpreter.GetTablesAsync(filter);
        cancellationToken.ThrowIfCancellationRequested();
        filter.DatabaseObjectType=DatabaseObjectType.View;
        filter.ViewNames=name is null?null:[name];
        var views=await interpreter.GetViewsAsync(filter);
        cancellationToken.ThrowIfCancellationRequested();
        var dbType=ParseDatabaseType(connection.DatabaseType);
        var comparison=dbType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle or DatabaseType.DM or DatabaseType.MySql
            ?StringComparison.Ordinal:StringComparison.OrdinalIgnoreCase;
        return tables.Cast<DatabaseObject>().Concat(views)
            .Where(o=>(schema is null || string.Equals(o.Schema,schema,comparison)) &&
                (name is null || string.Equals(o.Name,name,comparison)) &&
                (dbType!=DatabaseType.MySql || string.Equals(o.Schema,database,StringComparison.Ordinal)))
            .Select(o=>ToNode(o,database,schema)).ToArray();
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetCompletionColumnsAsync(ConnectionItem expected,string database,
        DatabaseObject tableOrView,bool isView,CancellationToken cancellationToken=default)
    {
        var connection=await VerifyCompletionProfileAsync(expected,database,cancellationToken);
        return await ReadTableChildNodesAsync(connection,database,DbObjectChildType.Column,tableOrView,isView,cancellationToken,true);
    }

    public async Task<IReadOnlyList<DbObjectTreeNode>> GetTableChildNodesAsync(
        string connectionName,
        string databaseName,
        DbObjectChildType childFolderType,
        DatabaseObject tableOrView,
        bool isForView = false,
        CancellationToken cancellationToken = default)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
            return new List<DbObjectTreeNode>();

        return await ReadTableChildNodesAsync(connection,databaseName,childFolderType,tableOrView,isForView,cancellationToken,false);
    }

    private async Task<IReadOnlyList<DbObjectTreeNode>> ReadTableChildNodesAsync(ConnectionItem connection,string databaseName,
        DbObjectChildType childFolderType,DatabaseObject tableOrView,bool isForView,CancellationToken cancellationToken,bool strictTarget)
    {
        var interpreter = CreateInterpreter(connection, databaseName);
        if(strictTarget)
        {
            interpreter.Option.AllowSqlServerDefaultDatabaseFallback=false;
            interpreter.Option.ThrowExceptionWhenErrorOccurs=true;
            interpreter.Option.MetadataCommandTimeoutSeconds=8;
            interpreter.Option.MetadataCancellationToken=cancellationToken;
        }
        var schema = tableOrView.Schema;

        var filter = new SchemaInfoFilter
        {
            Strict = true,
            Schema = schema,
            TableNames = new[] { tableOrView.Name },
            DatabaseObjectType = childFolderType switch
            {
                DbObjectChildType.Column => DatabaseObjectType.Column,
                DbObjectChildType.Trigger => DatabaseObjectType.Trigger,
                DbObjectChildType.Index => DatabaseObjectType.Index,
                DbObjectChildType.PrimaryKey => DatabaseObjectType.PrimaryKey | DatabaseObjectType.ForeignKey,
                DbObjectChildType.Constraint => DatabaseObjectType.Constraint,
                _ => DatabaseObjectType.None,
            },
        };

        if (isForView)
        {
            filter.ColumnType = ColumnType.ViewColumn;
            filter.IsForView = true;
        }

        // Do not abandon the provider task: the shared completion budget owns its slot.
        var schemaInfo = strictTarget ? await interpreter.GetSchemaInfoAsync(filter)
            : await WaitWithTokenAsync(interpreter.GetSchemaInfoAsync(filter), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        List<DbObjectTreeNode> nodes = new();

        switch (childFolderType)
        {
            case DbObjectChildType.Column:
                var columns=schemaInfo.TableColumns.AsEnumerable();
                if(strictTarget)
                {
                    // This object is already resolved from the actual catalog, not
                    // a user-typed name. Exact casing avoids merging case-distinct
                    // objects in databases with case-sensitive collations.
                    columns=columns.Where(c=>string.Equals(c.TableName,tableOrView.Name,StringComparison.Ordinal) &&
                        string.Equals(c.Schema??string.Empty,schema??string.Empty,StringComparison.Ordinal));
                }
                nodes.AddRange(columns
                    .OrderBy(c => c.Order)
                    .Select(c => CreateChildNode(c, c.Name, GetColumnText(c), DbObjectChildType.Column)));
                break;
            case DbObjectChildType.Trigger:
                nodes.AddRange(schemaInfo.TableTriggers
                    .OrderBy(t => t.Name)
                    .Select(t => CreateChildNode(t, t.Name, t.Name, DbObjectChildType.Trigger)));
                break;
            case DbObjectChildType.Index:
                nodes.AddRange(schemaInfo.TableIndexes
                    .OrderBy(i => i.Name)
                    .Select(i => CreateChildNode(i, i.Name, GetIndexText(i), DbObjectChildType.Index)));
                break;
            case DbObjectChildType.PrimaryKey:
                foreach (var pk in schemaInfo.TablePrimaryKeys.OrderBy(k => k.Name))
                {
                    string text = string.IsNullOrEmpty(pk.Name)
                        ? $"PK_{tableOrView.Name}(unnamed)"
                        : GetKeyText(pk);
                    nodes.Add(CreateChildNode(pk, string.IsNullOrEmpty(pk.Name) ? $"PK_{tableOrView.Name}" : pk.Name, text, DbObjectChildType.PrimaryKey));
                }
                foreach (var fk in schemaInfo.TableForeignKeys.OrderBy(k => k.Name))
                {
                    string text = string.IsNullOrEmpty(fk.Name)
                        ? $"FK_{tableOrView.Name}(unnamed)"
                        : GetForeignKeyText(fk);
                    nodes.Add(CreateChildNode(fk, string.IsNullOrEmpty(fk.Name) ? $"FK_{tableOrView.Name}" : fk.Name, text, DbObjectChildType.ForeignKey));
                }
                break;
            case DbObjectChildType.Constraint:
                nodes.AddRange(schemaInfo.TableConstraints
                    .OrderBy(c => c.Name)
                    .Select(c => CreateChildNode(c, c.Name, c.Name, DbObjectChildType.Constraint)));
                break;
        }

        return nodes;
    }

    /// <inheritdoc cref="IDbSchemaService.SearchMetadataAsync" />
    public async Task<IReadOnlyList<SearchResultItem>> SearchMetadataAsync(
        string connectionName,
        string keyword,
        int limitPerKind = 100,
        string? databaseName = null,
        string? schema = null,
        Action<string>? onWarning = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new MetadataSearchResultList();
        keyword = keyword?.Trim() ?? string.Empty;
        if (keyword.Length == 0 || limitPerKind <= 0) return result;
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken)
            ?? throw new InvalidOperationException($"找不到已保存的连接「{connectionName}」。");

        // Some providers complete catalog reads synchronously. Keep catalog traversal and
        // name matching off the UI thread even for those providers.
        var snapshot = connection.Clone();
        return await Task.Run(() => ScanCatalogsAsync(snapshot, keyword, limitPerKind, databaseName, schema, result, onWarning, cancellationToken), cancellationToken);
    }

    private async Task<IReadOnlyList<SearchResultItem>> ScanCatalogsAsync(ConnectionItem connection, string keyword,
        int limitPerKind, string? databaseName, string? schema, MetadataSearchResultList result, Action<string>? onWarning, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        void MarkIncomplete() => result.IsIncomplete = true;
        // 未指定范围时枚举该连接下的数据库；指定时严格限制到调用方所选数据库。
        var databaseNames = await GetDatabaseNamesForSearchAsync(connection, databaseName, MarkIncomplete, errors, cancellationToken);
        int Remaining(SearchObjectKind kind, Dictionary<SearchObjectKind, int> counts)
            => limitPerKind - counts.GetValueOrDefault(kind);
        var counters = new Dictionary<SearchObjectKind, int>();

        foreach (var dbName in databaseNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 全部类别都达到上限时提前结束。
            if (counters.Count >= 6 && counters.Values.All(c => c >= limitPerKind))
                break;

            DbInterpreter interpreter;
            try
            {
                interpreter = CreateInterpreter(connection, dbName);
            }
            catch (Exception ex)
            {
                MarkIncomplete();
                errors.Add($"数据库 {dbName} 无法创建元数据解释器：{ex.Message}");
                continue;
            }

            // 表 / 视图 / 过程 / 函数 / 序列：取全量后内存模糊过滤（跨库一致，不依赖方言 SQL）。
            var objectFilter = new SchemaInfoFilter { Schema = schema };
            var matchedTables = await SafeFetchAsync(
                () => interpreter.GetTablesAsync(objectFilter),
                $"数据库 {dbName} 的表元数据",
                errors,
                item => MatchesKeyword(item.Name, keyword),
                Remaining(SearchObjectKind.Table, counters), MarkIncomplete, cancellationToken);

            foreach (var t in matchedTables)
            {
                AddResult(result, counters, SearchObjectKind.Table,
                    connection.Name, dbName, t.Schema, t.Name, null, limitPerKind);
            }

            var views = await SafeFetchAsync(
                () => interpreter.GetViewsAsync(objectFilter),
                $"数据库 {dbName} 的视图元数据",
                errors,
                item => MatchesKeyword(item.Name, keyword),
                Remaining(SearchObjectKind.View, counters), MarkIncomplete, cancellationToken);

            foreach (var v in views)
            {
                AddResult(result, counters, SearchObjectKind.View,
                    connection.Name, dbName, v.Schema, v.Name, null, limitPerKind);
            }

            if (interpreter.SupportDbObjectType.HasFlag(DatabaseObjectType.Procedure))
            {
                var procedures = await SafeFetchAsync(
                    () => interpreter.GetProceduresAsync(objectFilter),
                    $"数据库 {dbName} 的存储过程元数据",
                    errors,
                    item => MatchesKeyword(item.Name, keyword),
                    Remaining(SearchObjectKind.Procedure, counters), MarkIncomplete, cancellationToken);

                foreach (var p in procedures)
                {
                    AddResult(result, counters, SearchObjectKind.Procedure,
                        connection.Name, dbName, p.Schema, p.Name, null, limitPerKind);
                }
            }

            if (interpreter.SupportDbObjectType.HasFlag(DatabaseObjectType.Function))
            {
                var functions = await SafeFetchAsync(
                    () => interpreter.GetFunctionsAsync(objectFilter),
                    $"数据库 {dbName} 的函数元数据",
                    errors,
                    item => MatchesKeyword(item.Name, keyword),
                    Remaining(SearchObjectKind.Function, counters), MarkIncomplete, cancellationToken);

                foreach (var f in functions)
                {
                    AddResult(result, counters, SearchObjectKind.Function,
                        connection.Name, dbName, f.Schema, f.Name, null, limitPerKind);
                }
            }

            if (interpreter.SupportDbObjectType.HasFlag(DatabaseObjectType.Sequence))
            {
                var sequences = await SafeFetchAsync(
                    () => interpreter.GetSequencesAsync(objectFilter),
                    $"数据库 {dbName} 的序列元数据",
                    errors,
                    item => MatchesKeyword(item.Name, keyword),
                    Remaining(SearchObjectKind.Sequence, counters), MarkIncomplete, cancellationToken);

                foreach (var s in sequences)
                {
                    AddResult(result, counters, SearchObjectKind.Sequence,
                        connection.Name, dbName, s.Schema, s.Name, null, limitPerKind);
                }
            }

            // 列名和表名是独立条件。必须扫描当前范围内的全部列，不能以表名是否命中
            // 作为前提，否则搜索 "id" 会遗漏 users.id、orders.id 等绝大多数结果。
            var columns = await SafeFetchAsync(
                () => interpreter.GetTableColumnsAsync(new SchemaInfoFilter { Schema = schema }),
                $"数据库 {dbName} 的列元数据",
                errors,
                column => MatchesKeyword(column.Name, keyword),
                Remaining(SearchObjectKind.Column, counters), MarkIncomplete, cancellationToken);

            foreach (var column in columns)
            {
                AddResult(result, counters, SearchObjectKind.Column,
                    connection.Name, dbName, column.Schema,
                    column.Name, column.TableName, limitPerKind);
            }
        }

        foreach (var error in errors)
            onWarning?.Invoke(error);
        if (errors.Count > 0)
            result.IsIncomplete = true;

        var route = ScheduleConnectionBinding.Capture(connection);
        foreach (var hit in result)
        {
            hit.SourceProfileId = connection.Id;
            hit.SourceRoute = route;
        }
        return result;
    }

    /// <summary>枚举参与搜索的数据库列表：目标库优先，其余按名称排序。</summary>
    private async Task<List<string>> GetDatabaseNamesForSearchAsync(ConnectionItem connection, string? databaseName, Action markIncomplete, List<string> errors, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(databaseName))
            return new List<string> { databaseName };

        var names = new List<string>();
        var targetDb = connection.Database;

        try
        {
            var interpreter = CreateCatalogInterpreter(connection);
            var databases = await interpreter.GetDatabasesAsync();
            names.AddRange(databases.Select(d => d.Name).Where(n => !string.IsNullOrEmpty(n)));
        }
        catch (Exception ex)
        {
            markIncomplete(); // 回退到配置的目标库，但不能声称目录扫描完整。
            errors.Add($"枚举数据库失败，已退化为仅搜索目标库：{ex.Message}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var comparer = connection.DatabaseType is DatabaseTypeNames.Postgres or DatabaseTypeNames.KingbaseES
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        if (!string.IsNullOrEmpty(targetDb) && !names.Contains(targetDb, comparer))
        {
            names.Insert(0, targetDb);
        }
        else if (!string.IsNullOrEmpty(targetDb))
        {
            names.RemoveAll(n => comparer.Equals(n, targetDb));
            names.Insert(0, targetDb);
        }

        return names.Distinct(comparer).ToList();
    }

    /// <summary>获取对象列表：单类别失败时记录错误并返回空集合，避免中断其他类别的搜索。</summary>
    private static async Task<List<T>> SafeFetchAsync<T>(
        Func<Task<List<T>>> fetch,
        string description,
        List<string> errors,
        Func<T, bool> predicate,
        int limit,
        Action markIncomplete,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0) return [];
        try
        {
            var items = await fetch();
            cancellationToken.ThrowIfCancellationRequested();
            var matches = new List<T>();
            if (items is null) return matches;
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!predicate(item)) continue;
                matches.Add(item);
                if (matches.Count == limit) break;
            }
            return matches;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            markIncomplete();
            errors.Add($"{description}读取失败：{ex.Message}");
            return new List<T>();
        }
    }

    /// <summary>不区分大小写的包含匹配。</summary>
    private static bool MatchesKeyword(string? name, string keyword)
        => !string.IsNullOrEmpty(name)
           && name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>添加一条搜索结果并累加对应类别的计数。</summary>
    private static void AddResult(
        List<SearchResultItem> result,
        Dictionary<SearchObjectKind, int> counters,
        SearchObjectKind kind,
        string connectionName,
        string databaseName,
        string? schema,
        string name,
        string? parentName,
        int limitPerKind)
    {
        counters.TryGetValue(kind, out var count);
        if (count >= limitPerKind)
            return;

        counters[kind] = count + 1;
        result.Add(new SearchResultItem
        {
            Kind = kind,
            ConnectionName = connectionName,
            DatabaseName = databaseName,
            Schema = schema,
            Name = name,
            ParentName = parentName,
        });
    }

    /// <summary>在父节点下添加类型文件夹（Tables / Views / Procedures 等）。</summary>
    private void AddTypeFolders(DbObjectTreeNode parent, DbInterpreter interpreter, string databaseName, string? schema)
    {
        var supported = interpreter.SupportDbObjectType;

        AddFolder(parent, "Tables", DatabaseObjectType.Table, databaseName, schema);
        AddFolder(parent, "Views", DatabaseObjectType.View, databaseName, schema);

        if (supported.HasFlag(DatabaseObjectType.Function))
            AddFolder(parent, "Functions", DatabaseObjectType.Function, databaseName, schema);

        if (supported.HasFlag(DatabaseObjectType.Procedure))
            AddFolder(parent, "Procedures", DatabaseObjectType.Procedure, databaseName, schema);

        if (supported.HasFlag(DatabaseObjectType.Type))
            AddFolder(parent, "Types", DatabaseObjectType.Type, databaseName, schema);

        if (supported.HasFlag(DatabaseObjectType.Sequence))
            AddFolder(parent, "Sequences", DatabaseObjectType.Sequence, databaseName, schema);

        // 各解释器均实现了 GetTableTriggersAsync；DuckDB 无触发器，其余数据库统一提供全局目录。
        if (interpreter.DatabaseType != DatabaseType.DuckDB)
            AddFolder(parent, "Triggers", DatabaseObjectType.Trigger, databaseName, schema);
    }

    /// <summary>按 Schema 数量构造数据库子节点：多 Schema 时分组，其他情况直接放置类型文件夹。</summary>
    private void AddDatabaseChildren(DbObjectTreeNode databaseNode, ConnectionItem connection, DbInterpreter interpreter, IReadOnlyList<DatabaseSchema> schemas)
    {
        if (schemas.Count > 1)
        {
            foreach (var schema in schemas.OrderBy(s => s.Name))
            {
                var schemaNode = new DbObjectTreeNode
                {
                    Name = schema.Name,
                    Text = schema.Name,
                    NodeType = DbObjectTreeNodeType.Schema,
                    DatabaseObjectType = DatabaseObjectType.None,
                    DatabaseName = databaseNode.Name,
                    Schema = schema.Name,
                    DbObject = schema,
                };
                AddTypeFolders(schemaNode, interpreter, databaseNode.Name, schema.Name);
                databaseNode.AddChild(schemaNode);
            }
        }
        else
        {
            // 单 Schema：传入过滤条件，避免查询混入其他 Schema 的对象；MySQL/SQLite 无 Schema 时为 null。
            string? singleSchema = schemas.Count == 1 ? schemas[0].Name : null;
            AddTypeFolders(databaseNode, interpreter, databaseNode.Name, singleSchema);
        }

        foreach (var folder in DbPrincipalCatalog.CreateFolders(connection, databaseNode.Name))
            databaseNode.AddChild(folder);
        foreach (var folder in DbAdminCatalog.CreateFolders(connection, databaseNode.Name))
            databaseNode.AddChild(folder);
    }

    /// <summary>为按需加载的数据库预置占位节点，以显示展开箭头。</summary>
    private static void AddDatabasePlaceholder(DbObjectTreeNode databaseNode)
    {
        databaseNode.AddChild(new DbObjectTreeNode
        {
            Name = "_Placeholder_",
            Text = string.Empty,
            NodeType = DbObjectTreeNodeType.Folder,
            IsPlaceholder = true,
        });
    }

    private static void AddFolder(DbObjectTreeNode parent, string text, DatabaseObjectType type, string databaseName, string? schema)
    {
        var folder = new DbObjectTreeNode
        {
            Name = text,
            Text = text,
            NodeType = DbObjectTreeNodeType.Folder,
            DatabaseObjectType = type,
            DatabaseName = databaseName,
            Schema = schema,
        };
        // 预置占位子节点以显示展开箭头，点击展开时再懒加载真实对象。
        folder.AddChild(new DbObjectTreeNode
        {
            Name = "_Placeholder_",
            Text = string.Empty,
            NodeType = DbObjectTreeNodeType.Folder,
            IsPlaceholder = true,
        });
        parent.AddChild(folder);
    }

    /// <summary>
    /// SQL Server 专用：在单连接上读取数据库列表，再用 ChangeDatabase 顺序枚举各库的 schema。
    /// 首次连接时避免为每个库建立独立物理连接，也避免数据库列表与 schema 枚举各自建立连接。
    /// 单个库无权限或切换失败时静默返回空 schema 列表（与 TryGetSchemasAsync 行为一致）。
    /// </summary>
    private static async Task<(List<Database> Databases, List<DatabaseSchema>[] SchemaLists)> GetSchemasSingleConnectionAsync(
        SqlServerInterpreter interpreter, CancellationToken cancellationToken)
    {
        using var dbConnection = interpreter.CreateConnection();

        // GetDatabasesAsync 会在需要时打开连接；之后的 ChangeDatabase 与 schema 查询复用它。
        var databases = (await WaitWithTokenAsync(interpreter.GetDatabasesAsync(dbConnection), cancellationToken))
            .OrderBy(d => d.Name)
            .ToList();
        var schemaLists = new List<DatabaseSchema>[databases.Count];

        for (int i = 0; i < databases.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                dbConnection.ChangeDatabase(databases[i].Name);
                schemaLists[i] = await WaitWithTokenAsync(interpreter.GetDatabaseSchemasAsync(dbConnection), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                schemaLists[i] = new List<DatabaseSchema>();
            }
        }

        return (databases, schemaLists);
    }

    /// <summary>
    /// 解释器 API 未透传取消令牌：取消时停止等待，并观察被放弃任务的异常，
    /// 避免后台查询最终失败时产生未观察任务异常。
    /// </summary>
    private static async Task<T> WaitWithTokenAsync<T>(Task<T> task, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return await task;

        try
        {
            return await task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<List<DatabaseSchema>> TryGetSchemasAsync(
        ConnectionItem connection,
        DbInterpreter interpreter,
        string databaseName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // 仅对支持多 Schema 的数据库（SQL Server/Postgres/KingbaseES/DuckDB/Oracle/DM）枚举；其余返回空。
            if (connection.DatabaseType is DatabaseTypeNames.SqlServer or DatabaseTypeNames.Postgres or DatabaseTypeNames.KingbaseES)
            {
                // 调用方已为目标库创建解释器；Schema 查询必须在该库自己的连接上执行。
                return await WaitWithTokenAsync(interpreter.GetDatabaseSchemasAsync(), cancellationToken);
            }
            if (connection.DatabaseType == DatabaseTypeNames.DuckDB)
            {
                // DuckDB 的 Database 是文件路径或 :memory: 数据源，而非 catalog 名；复用原连接配置。
                return await WaitWithTokenAsync(interpreter.GetDatabaseSchemasAsync(), cancellationToken);
            }
            if (connection.DatabaseType is DatabaseTypeNames.Oracle or DatabaseTypeNames.DM)
            {
                return await WaitWithTokenAsync(interpreter.GetDatabaseSchemasAsync(), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 忽略枚举失败，退化为单 Schema。
        }

        return new List<DatabaseSchema>();
    }

    private static bool RequiresDeferredSchemaDiscovery(string databaseType)
        => databaseType is DatabaseTypeNames.Postgres or DatabaseTypeNames.KingbaseES or DatabaseTypeNames.DuckDB;

    private static DbObjectTreeNode ToNode(DatabaseObject dbObject, string databaseName, string? schema)
    {
        var node = new DbObjectTreeNode
        {
            Name = dbObject.Name,
            Text = string.IsNullOrEmpty(dbObject.Schema) ? dbObject.Name : $"{dbObject.Schema}.{dbObject.Name}",
            NodeType = DbObjectTreeNodeType.DbObject,
            DatabaseObjectType = GetObjectType(dbObject),
            DatabaseName = databaseName,
            Schema = dbObject.Schema ?? schema,
            DbObject = dbObject,
        };

        // 表/视图拥有可展开的子节点（列/索引/键/约束/触发器）。
        // 视图没有索引/主键/外键/约束，仅保留 Columns，避免展开时以视图名执行无效查询。
        if (dbObject is Table or View)
        {
            AddTableChildFolders(node, isView: dbObject is View);
        }

        return node;
    }

    /// <summary>
    /// 添加表/视图子文件夹（带占位子节点以显示展开箭头，点击展开时懒加载）。
    /// 视图仅保留 Columns；表才有 Triggers/Indexes/Keys/Constraints。
    /// </summary>
    private static void AddTableChildFolders(DbObjectTreeNode parent, bool isView)
    {
        AddChildFolder(parent, "Columns", DatabaseObjectType.Column);

        if (isView)
            return;

        AddChildFolder(parent, "Triggers", DatabaseObjectType.Trigger);
        AddChildFolder(parent, "Indexes", DatabaseObjectType.Index);
        AddChildFolder(parent, "Keys", DatabaseObjectType.PrimaryKey);
        AddChildFolder(parent, "Constraints", DatabaseObjectType.Constraint);
    }

    /// <summary>添加表/视图子文件夹（带占位子节点以显示展开箭头，点击展开时懒加载）。</summary>
    private static void AddChildFolder(DbObjectTreeNode parent, string name, DatabaseObjectType type)
    {
        var folder = new DbObjectTreeNode
        {
            Name = name,
            Text = name,
            NodeType = DbObjectTreeNodeType.ChildFolder,
            DatabaseObjectType = type,
            DatabaseName = parent.DatabaseName,
            Schema = parent.Schema,
        };
        folder.AddChild(new DbObjectTreeNode
        {
            Name = "_Placeholder_",
            Text = string.Empty,
            NodeType = DbObjectTreeNodeType.ChildFolder,
            IsPlaceholder = true,
        });
        parent.AddChild(folder);
    }

    private static DbObjectTreeNode CreateChildNode(DatabaseObject obj, string name, string text, DbObjectChildType childType)
    {
        return new DbObjectTreeNode
        {
            Name = name,
            Text = text,
            NodeType = DbObjectTreeNodeType.ChildObject,
            DatabaseObjectType = childType switch
            {
                DbObjectChildType.Column => DatabaseObjectType.Column,
                DbObjectChildType.Trigger => DatabaseObjectType.Trigger,
                DbObjectChildType.Index => DatabaseObjectType.Index,
                DbObjectChildType.PrimaryKey => DatabaseObjectType.PrimaryKey,
                DbObjectChildType.ForeignKey => DatabaseObjectType.ForeignKey,
                DbObjectChildType.Constraint => DatabaseObjectType.Constraint,
                _ => DatabaseObjectType.None,
            },
            DbObject = obj,
            Schema = obj.Schema,
        };
    }

    /// <summary>生成表/视图列显示文本（名称 + 类型/可空等）。</summary>
    private static string GetColumnText(TableColumn column)
    {
        var sb = new System.Text.StringBuilder(column.Name);

        string dataType = column.DataType;
        if (!string.IsNullOrEmpty(column.DataTypeSchema))
        {
            dataType = $"{column.DataTypeSchema}.{dataType}";
        }

        sb.Append($" ({dataType}");

        if (column.IsNullable)
            sb.Append(", nullable");
        else
            sb.Append(", not null");

        if (column.IsIdentity)
            sb.Append(", identity");

        sb.Append(')');

        return sb.ToString();
    }

    private static string GetIndexText(TableIndex index)
    {
        string columns = string.Join(",", index.Columns.OrderBy(c => c.Order).Select(c => c.ColumnName));
        string content = index.Columns.Count > 0 ? (index.IsUnique ? $"(Unique, {columns})" : $"({columns})")
                                                 : (index.IsUnique ? "(Unique)" : "");
        return $"{index.Name}{content}";
    }

    private static string GetKeyText(TablePrimaryKey key)
    {
        string columns = string.Join(",", key.Columns.OrderBy(c => c.Order).Select(c => c.ColumnName));
        return $"{key.Name} ({columns})";
    }

    private static string GetForeignKeyText(TableForeignKey key)
    {
        var sb = new System.Text.StringBuilder(string.IsNullOrEmpty(key.Name) ? "FK" : key.Name);
        string columns = string.Join(",", key.Columns.OrderBy(c => c.Order).Select(c => c.ColumnName));
        string refColumns = string.Join(",", key.Columns.OrderBy(c => c.Order).Select(c => c.ReferencedColumnName));
        string refTable = string.IsNullOrEmpty(key.ReferencedSchema) ? key.ReferencedTableName : $"{key.ReferencedSchema}.{key.ReferencedTableName}";
        sb.Append($" ({columns}) → {refTable}({refColumns})");
        return sb.ToString();
    }

    private DbInterpreter CreateCatalogInterpreter(ConnectionItem connection)
        // PG 系驱动在未指定数据库时尝试连接同名用户数据库。
        => CreateInterpreter(connection, useConnectionDatabase: ParseDatabaseType(connection.DatabaseType) is DatabaseType.Postgres or DatabaseType.KingbaseES);

    private DbInterpreter CreateInterpreter(ConnectionItem connection, string? databaseOverride = null, bool useConnectionDatabase = true)
    {
        var dbType = ParseDatabaseType(connection.DatabaseType);

        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);
        // 文件数据库必须保留数据源路径；清空 SQLite 路径会误连临时空库。
        connectionInfo.Database = ConnectionHelper.IsFileDatabase(dbType)
            ? connection.Database
            : useConnectionDatabase ? (string.IsNullOrEmpty(databaseOverride) ? connection.Database : databaseOverride) : null;

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Simple,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    private static DatabaseObjectType GetObjectType(DatabaseObject obj)
        => obj switch
        {
            Table => DatabaseObjectType.Table,
            View => DatabaseObjectType.View,
            Procedure => DatabaseObjectType.Procedure,
            Function => DatabaseObjectType.Function,
            Sequence => DatabaseObjectType.Sequence,
            UserDefinedType => DatabaseObjectType.Type,
            TableTrigger => DatabaseObjectType.Trigger,
            _ => DatabaseObjectType.None,
        };

    private static DatabaseType ParseDatabaseType(string databaseType)
    {
        if (Enum.TryParse<DatabaseType>(databaseType, true, out var type))
            return type;
        return DatabaseType.Unknown;
    }
}

using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 查询服务实现。阶段 2/3：接入 <see cref="DbInterpreter"/> 真正执行 SQL 并返回结果集，
/// 并支持事务生命周期（Commit / Rollback / Auto-commit）。
/// </summary>
public class DefaultQueryService : IQueryService
{
    private readonly IDbConnectionService _connectionService;
    private readonly IAppSettingsService? _appSettings;

    /// <summary>每个连接名对应的活动事务状态（连接名 → 事务上下文）。</summary>
    private readonly ConcurrentDictionary<string, TransactionContext> _transactions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _manualCommit = new(StringComparer.OrdinalIgnoreCase);
    // 按引用计数回收：没有等待/执行中的操作时移除并释放信号量。
    private readonly Dictionary<string, ConnectionGate> _connectionLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gateSync = new();

    /// <summary>对象浏览器已建立连接的集合（逻辑已连接状态）。</summary>
    private readonly HashSet<string> _connected = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _connectedLock = new();
    private readonly Dictionary<string, ConnectionItem> _connectedProfiles = new(StringComparer.OrdinalIgnoreCase);

    public DefaultQueryService(IDbConnectionService connectionService, IAppSettingsService? appSettings = null)
    {
        _connectionService = connectionService;
        _appSettings = appSettings;
    }

    /// <summary>后台脚本使用独立自动提交连接，不复用交互查询的事务或连接状态。</summary>
    public async Task<QueryResult> ExecuteStandaloneAsync(ConnectionItem connection, string sql,
        CancellationToken cancellationToken = default, int commandTimeoutSeconds = 600)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return new QueryResult { ErrorMessage = "SQL 语句不能为空。" };
        var interpreter = CreateInterpreter(connection);
        // 读取与物化可能耗时较长，放到线程池执行，避免占用 UI 上下文。
        return await Task.Run(() => ExecuteAutoCommitAsync(connection.Name, interpreter, sql,
            cancellationToken, commandTimeoutSeconds), cancellationToken);
    }

    public async Task<QueryResult> ExecuteAsync(
        string connectionName, string sql, CancellationToken cancellationToken = default,
        int commandTimeoutSeconds = 60, string? databaseName = null)
    {
        try
        {
            // 大结果集读取在 UI 上下文同步占用会卡住界面，统一在线程池中执行。
            return await Task.Run(() => InConnectionAsync(connectionName,
                () => ExecuteCoreAsync(connectionName, sql, cancellationToken, commandTimeoutSeconds, databaseName), cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new QueryResult { ErrorMessage = "查询已取消。", IsCancelled = true };
        }
    }

    private async Task<QueryResult> ExecuteCoreAsync(
        string connectionName,
        string sql,
        CancellationToken cancellationToken = default,
        int commandTimeoutSeconds = 60,
        string? databaseName = null)
    {
        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null)
        {
            return new QueryResult
            {
                ErrorMessage = $"未找到连接 '{connectionName}'。",
            };
        }

        if (string.IsNullOrWhiteSpace(sql))
        {
            return new QueryResult
            {
                ErrorMessage = "SQL 语句不能为空。",
            };
        }

        if (!IsConnected(connectionName))
        {
            return new QueryResult
            {
                ErrorMessage = $"连接 '{connectionName}' 已断开，请先在对象浏览器中重新连接后再执行。",
            };
        }

        if (!MatchesConnectedProfile(connectionName, connection))
            return new QueryResult { ErrorMessage = "连接配置已变更。请先结束原事务并断开，再重新连接后执行。" };

        var interpreter = CreateInterpreter(connection, databaseName);

        if (!IsAutoCommit(connectionName) && !_transactions.ContainsKey(connectionName)
            && !await BeginTransactionCoreAsync(connectionName, cancellationToken, databaseName))
            return new QueryResult { ErrorMessage = "无法开启手动事务，请检查连接。" };

        // 若当前处于手动事务中，则在该事务连接上执行（使语句纳入同一事务）。
        if (_transactions.TryGetValue(connectionName, out var ctx) && ctx is not null)
        {
            var targetDatabase = string.IsNullOrWhiteSpace(databaseName) ? connection.Database : databaseName;
            if (connection.DatabaseType is DatabaseTypeNames.SqlServer or DatabaseTypeNames.MySql or DatabaseTypeNames.Postgres or DatabaseTypeNames.KingbaseES
                && !string.IsNullOrWhiteSpace(targetDatabase)
                && !string.Equals(ctx.Connection.Database, targetDatabase, StringComparison.Ordinal))
                return new QueryResult { ErrorMessage = "当前事务属于其他数据库，请先提交或回滚事务后再执行。" };
            return await ExecuteInTransactionAsync(ctx, interpreter, connectionName, sql, cancellationToken, commandTimeoutSeconds);
        }

        // 自动提交模式：直接执行。
        return await ExecuteAutoCommitAsync(connectionName, interpreter, sql, cancellationToken, commandTimeoutSeconds);
    }

    /// <summary>在活动事务上下文中执行 SQL（查询或非查询均在同一事务连接上执行）。</summary>
    private async Task<QueryResult> ExecuteInTransactionAsync(
        TransactionContext ctx,
        DbInterpreter interpreter,
        string connectionName,
        string sql,
        CancellationToken cancellationToken,
        int commandTimeoutSeconds)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return await ExecuteCommandAsync(ctx.Connection, ctx.Transaction, sql,
                cancellationToken, commandTimeoutSeconds, sw);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new QueryResult { ErrorMessage = "查询已取消。", IsCancelled = true, ElapsedMilliseconds = sw.ElapsedMilliseconds };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return CreateErrorResult(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>自动提交模式下的单条 SQL 执行。</summary>
    private async Task<QueryResult> ExecuteAutoCommitAsync(
        string connectionName,
        DbInterpreter interpreter,
        string sql,
        CancellationToken cancellationToken,
        int commandTimeoutSeconds)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            using var dbConnection = interpreter.CreateConnection();

            await dbConnection.OpenAsync(cancellationToken);
            return await ExecuteCommandAsync(dbConnection, null, sql,
                cancellationToken, commandTimeoutSeconds, sw);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new QueryResult { ErrorMessage = "查询已取消。", IsCancelled = true, ElapsedMilliseconds = sw.ElapsedMilliseconds };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return CreateErrorResult(ex.Message, sw.ElapsedMilliseconds);
        }
    }

    // ExecuteReader also executes DML/DDL. Never retry a command just because it has no columns.
    private async Task<QueryResult> ExecuteCommandAsync(
        DbConnection connection, DbTransaction? transaction, string sql,
        CancellationToken cancellationToken, int timeoutSeconds, Stopwatch stopwatch)
    {
        if (connection is Oracle.ManagedDataAccess.Client.OracleConnection)
            DatabaseInterpreter.Geometry.GeometryUtility.Hook();

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = timeoutSeconds > 0 ? timeoutSeconds : DbInterpreter.Setting.CommandTimeout;
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sets = new List<QueryResult>();
        // SQLite 驱动（Microsoft.Data.Sqlite/System.Data.SQLite）的 GetBytes 在表达式 BLOB 列上会触发
        // 原生层访问冲突，不进行长度探测，回退到 GetValue 后再按配额判定。
        string? connectionTypeName = connection.GetType().FullName;
        bool allowBlobLengthProbe = connectionTypeName is not (
            "Microsoft.Data.Sqlite.SqliteConnection" or "System.Data.SQLite.SQLiteConnection");
        long retainedCharacters = 0;
        int retainedRows = 0;
        bool truncated = false;
        int maxRows = _appSettings?.Settings.QueryResultMaxRows ?? 100000;
        const long maxCharacters = 16 * 1024 * 1024;
        do
        {
            bool capture = reader.FieldCount > 0 && sets.Count < 64;
            var columns = capture ? Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList() : new List<string>();
            var rows = new List<IReadOnlyList<string>>();
            var nullsByRow = new List<BitArray?>();
            bool setTruncated = reader.FieldCount > 0 && !capture;
            int fieldCount = capture ? reader.FieldCount : 0;
            var binaryFields = new bool[fieldCount];
            for (int i = 0; i < fieldCount; i++)
            {
                try { binaryFields[i] = reader.GetFieldType(i) == typeof(byte[]); }
                catch { binaryFields[i] = false; }
            }
            // 已在线程池执行（ExecuteAsync / ExecuteStandaloneAsync 均通过 Task.Run 调度），
            // 同步 Read 避免每行创建异步状态机；逐行检查取消令牌以保持可取消性。
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!capture) continue;
                if (retainedRows >= maxRows || retainedCharacters >= maxCharacters)
                {
                    setTruncated = true;
                    continue;
                }
                var values = new string[fieldCount];
                BitArray? nulls = null;
                long remaining = maxCharacters - retainedCharacters;
                long size = 24L * fieldCount;
                bool rowOverflow = false;
                for (int i = 0; i < fieldCount; i++)
                {
                    if (!TryReadCellText(reader, i, binaryFields[i], allowBlobLengthProbe, remaining - size,
                            out var text, out bool isNull, out rowOverflow))
                        break;
                    if (isNull) (nulls ??= new BitArray(fieldCount))[i] = true;
                    size += text.Length;
                    values[i] = text;
                }
                if (rowOverflow)
                {
                    setTruncated = true;
                    continue;
                }
                retainedCharacters += size;
                retainedRows++;
                rows.Add(values);
                nullsByRow.Add(nulls);
            }
            truncated |= setTruncated;
            if (capture) sets.Add(new QueryResult { Columns = columns, Rows = rows, NullCellsByRow = nullsByRow, RowCount = rows.Count, IsTruncated = setTruncated });
        } while (await reader.NextResultAsync(cancellationToken));

        stopwatch.Stop();
        return new QueryResult
        {
            Columns = sets.FirstOrDefault()?.Columns ?? Array.Empty<string>(),
            Rows = sets.FirstOrDefault()?.Rows ?? Array.Empty<IReadOnlyList<string>>(),
            NullCellsByRow = sets.FirstOrDefault()?.NullCellsByRow,
            ResultSets = sets,
            IsTruncated = truncated,
            WarningMessage = truncated ? $"结果已截断：单次最多保留 64 个结果集、{maxRows} 行和约 32 MiB 文本；后续语句仍已执行。" : null,
            IsNonQuery = sets.Count == 0,
            RowCount = sets.Count == 0 ? Math.Max(0, reader.RecordsAffected) : sets[0].RowCount,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
        };
    }

    /// <summary>
    /// 读取单个单元格文本：支持安全长度探测的驱动会先用 GetBytes 获取 BLOB 长度并按剩余配额判定，
    /// 避免大 BLOB 在超限前被完整读入内存；其余驱动回退到 GetValue 并在取得值后按配额判定。
    /// </summary>
    internal static byte[] ReadDeclaredBlob(int length, Func<byte[], int, int, long> read)
    {
        var bytes = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int remaining = length - offset;
            long count = read(bytes, offset, remaining);
            if (count <= 0 || count > remaining)
                throw new InvalidDataException("BLOB 读取长度与驱动声明不符，未返回不完整数据。");
            offset += (int)count;
        }
        return bytes;
    }

    private static bool TryReadCellText(DbDataReader reader, int ordinal, bool binaryField,
        bool allowBlobLengthProbe, long budget, out string text, out bool isNull, out bool overflow)
    {
        isNull = false;
        overflow = false;
        text = string.Empty;
        if (binaryField && allowBlobLengthProbe)
        {
            if (reader.IsDBNull(ordinal))
            {
                isNull = true;
                return true;
            }

            long blobLength = -1;
            try { blobLength = reader.GetBytes(ordinal, 0, null, 0, 0); }
            catch { blobLength = -1; }

            if (blobLength >= 0)
            {
                long hexLength = 2L + blobLength * 2L;
                if (hexLength > budget || blobLength > int.MaxValue - 4)
                {
                    overflow = true;
                    return false;
                }
                try
                {
                    var bytes = ReadDeclaredBlob((int)blobLength,
                        (buffer, offset, count) => reader.GetBytes(ordinal, offset, buffer, offset, count));
                    text = "0x" + Convert.ToHexString(bytes);
                    return true;
                }
                catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
                {
                    // 驱动不支持通过 GetBytes 读取时回退到 GetValue。
                }
            }
        }

        // 单次 GetValue 同时完成取值与 NULL 判定，避免每列两次驱动调用。
        var value = reader.GetValue(ordinal);
        if (value is null or DBNull)
        {
            isNull = true;
            return true;
        }
        if (value is byte[] bytesValue)
        {
            long hexLength = 2L + bytesValue.Length * 2L;
            if (hexLength > budget)
            {
                overflow = true;
                return false;
            }
            text = "0x" + Convert.ToHexString(bytesValue);
            return true;
        }
        text = value.ToString() ?? string.Empty;
        if (text.Length > budget)
        {
            overflow = true;
            return false;
        }
        return true;
    }

    public Task<bool> BeginTransactionAsync(string connectionName, CancellationToken cancellationToken = default, string? databaseName = null)
        => InConnectionAsync(connectionName, () => BeginTransactionCoreAsync(connectionName, cancellationToken, databaseName), cancellationToken);

    private async Task<bool> BeginTransactionCoreAsync(string connectionName, CancellationToken cancellationToken, string? databaseName)
    {
        // 已有活动事务，直接返回 false。
        if (!IsConnected(connectionName) || _transactions.ContainsKey(connectionName))
            return false;

        var connection = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        if (connection is null || !MatchesConnectedProfile(connectionName, connection))
            return false;

        var interpreter = CreateInterpreter(connection, databaseName);
        var dbConnection = interpreter.CreateConnection();

        try
        {
            await dbConnection.OpenAsync(cancellationToken);
            var dbTransaction = await dbConnection.BeginTransactionAsync(cancellationToken);

            if (!IsConnected(connectionName))
            {
                await dbTransaction.DisposeAsync();
                await dbConnection.DisposeAsync();
                return false;
            }

            var context = new TransactionContext
            {
                Connection = dbConnection,
                Transaction = dbTransaction,
                DatabaseName = interpreter.DatabaseType == DatabaseType.Sqlite || string.IsNullOrWhiteSpace(dbConnection.Database)
                    ? interpreter.ConnectionInfo.Database : dbConnection.Database,
            };

            if (!_transactions.TryAdd(connectionName, context))
            {
                await dbTransaction.DisposeAsync();
                await dbConnection.DisposeAsync();
                return false;
            }

            _manualCommit[connectionName] = 0;
            return true;
        }
        catch
        {
            try { await dbConnection.DisposeAsync(); } catch { /* 忽略 */ }
            return false;
        }
    }

    public Task<bool> CommitAsync(string connectionName, CancellationToken cancellationToken = default)
        => InConnectionAsync(connectionName, () => CommitCoreAsync(connectionName, cancellationToken), cancellationToken);

    private async Task<bool> CommitCoreAsync(string connectionName, CancellationToken cancellationToken)
    {
        if (!_transactions.TryRemove(connectionName, out var ctx) || ctx is null)
            return false;

        try
        {
            if (ctx.Transaction?.Connection is not null)
            {
                await ctx.Transaction.CommitAsync(cancellationToken);
            }

            return true;
        }
        catch
        {
            // 提交失败则尝试回滚。
            try { await ctx.Transaction.RollbackAsync(CancellationToken.None); } catch { /* 忽略 */ }
            return false;
        }
        finally
        {
            try { await ctx.Transaction.DisposeAsync(); } catch { /* 忽略 */ }
            try { await ctx.Connection.DisposeAsync(); } catch { /* 忽略 */ }
        }
    }

    public Task<bool> RollbackAsync(string connectionName, CancellationToken cancellationToken = default)
        => InConnectionAsync(connectionName, () => RollbackCoreAsync(connectionName, cancellationToken), cancellationToken);

    private async Task<bool> RollbackCoreAsync(string connectionName, CancellationToken cancellationToken)
    {
        if (!_transactions.TryRemove(connectionName, out var ctx) || ctx is null)
            return false;

        try
        {
            if (ctx.Transaction?.Connection is not null)
            {
                await ctx.Transaction.RollbackAsync(cancellationToken);
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { await ctx.Transaction.DisposeAsync(); } catch { /* 忽略 */ }
            try { await ctx.Connection.DisposeAsync(); } catch { /* 忽略 */ }
        }
    }

    public bool IsTransactionActive(string connectionName)
        => _transactions.ContainsKey(connectionName);

    public string? GetTransactionDatabase(string connectionName)
        => _transactions.TryGetValue(connectionName, out var context) ? context.DatabaseName : null;

    public Task<bool> SetAutoCommitAsync(string connectionName, bool enabled, CancellationToken cancellationToken = default,
        bool commitActiveTransaction = true)
        => InConnectionAsync(connectionName, async () =>
        {
            if (!IsConnected(connectionName)) return false;
            if (!enabled)
            {
                _manualCommit[connectionName] = 0;
                return true;
            }
            if (_transactions.ContainsKey(connectionName)
                && (!commitActiveTransaction || !await CommitCoreAsync(connectionName, cancellationToken)))
                return false;
            _manualCommit.TryRemove(connectionName, out _);
            return true;
        }, cancellationToken);

    public bool IsAutoCommit(string connectionName)
        => !_manualCommit.ContainsKey(connectionName);

    public async Task CloseConnectionAsync(string connectionName)
    {
        lock (_connectedLock)
        {
            _connected.Remove(connectionName);
            _connectedProfiles.Remove(connectionName);
        }
        await InConnectionAsync(connectionName, async () =>
        {
            if (_transactions.ContainsKey(connectionName)) await RollbackCoreAsync(connectionName, CancellationToken.None);
            _manualCommit.TryRemove(connectionName, out _);
            SshTunnelManager.Close(connectionName);
            return true;
        }, CancellationToken.None);
    }

    private async Task<T> InConnectionAsync<T>(string connectionName, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var gate = AcquireGate(connectionName);
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            try { return await action(); }
            finally { gate.Semaphore.Release(); }
        }
        finally
        {
            ReleaseGate(connectionName, gate);
        }
    }

    private ConnectionGate AcquireGate(string connectionName)
    {
        lock (_gateSync)
        {
            if (!_connectionLocks.TryGetValue(connectionName, out var gate))
            {
                gate = new ConnectionGate();
                _connectionLocks[connectionName] = gate;
            }
            gate.References++;
            return gate;
        }
    }

    private void ReleaseGate(string connectionName, ConnectionGate gate)
    {
        lock (_gateSync)
        {
            if (--gate.References != 0) return;
            if (_connectionLocks.TryGetValue(connectionName, out var current) && ReferenceEquals(current, gate))
                _connectionLocks.Remove(connectionName);
        }

        // 已从字典移除且无其他使用者，可安全释放。
        gate.Semaphore.Dispose();
    }

    public bool IsConnected(string connectionName)
    {
        if (string.IsNullOrWhiteSpace(connectionName)) return false;
        lock (_connectedLock) return _connected.Contains(connectionName);
    }

    public string? GetConnectedDatabaseType(string connectionName)
    {
        lock (_connectedLock)
            return _connectedProfiles.GetValueOrDefault(connectionName)?.DatabaseType;
    }

    public void NotifyConnected(string connectionName)
    {
        if (string.IsNullOrWhiteSpace(connectionName)) return;
        lock (_connectedLock) _connected.Add(connectionName);
    }

    public void NotifyConnected(ConnectionItem connection)
    {
        if (string.IsNullOrWhiteSpace(connection.Name)) return;
        lock (_connectedLock)
        {
            _connected.Add(connection.Name);
            // Refreshing an object tree is not permission to switch a live query session to a new target.
            _connectedProfiles.TryAdd(connection.Name, connection.Clone());
        }
    }

    public async Task<bool> IsSavedTargetCurrentAsync(string connectionName, CancellationToken cancellationToken = default)
    {
        var saved = await _connectionService.FindSavedConnectionAsync(connectionName, cancellationToken);
        return saved is not null && IsConnected(connectionName) && MatchesConnectedProfile(connectionName, saved);
    }

    private bool MatchesConnectedProfile(string name, ConnectionItem saved)
    {
        lock (_connectedLock)
            return _connected.Contains(name) && (!_connectedProfiles.TryGetValue(name, out var bound) || bound.HasSameExecutionTarget(saved));
    }

    private DbInterpreter CreateInterpreter(ConnectionItem connection, string? databaseName = null)
    {
        var dbType = ParseDatabaseType(connection.DatabaseType);

        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);

        // 查询标签带有的数据库上下文（对象树选中的库）优先于连接配置的默认库；
        // Oracle 覆盖 Database 会破坏服务名连接串，SQLite 的 Database 是文件路径，二者不覆盖。
        if (!string.IsNullOrWhiteSpace(databaseName)
            && dbType is not (DatabaseType.Oracle or DatabaseType.Sqlite))
        {
            connectionInfo.Database = databaseName;
        }

        var option = new DbInterpreterOption
        {
            ThrowExceptionWhenErrorOccurs = false,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    private static DatabaseType ParseDatabaseType(string databaseType)
    {
        if (Enum.TryParse<DatabaseType>(databaseType, true, out var type))
            return type;
        return DatabaseType.Unknown;
    }

    private static QueryResult CreateErrorResult(string message, long elapsedMilliseconds)
    {
        // 常见驱动错误：PostgreSQL "LINE 3:"、MySQL "at line 3"、SQL Server "Line 3"。
        var match = Regex.Match(message ?? string.Empty, @"\b(?:LINE|Line|line)\s*(?<line>\d+)\b", RegexOptions.CultureInvariant);
        return new QueryResult
        {
            ErrorMessage = message,
            ElapsedMilliseconds = elapsedMilliseconds,
            ErrorLine = match.Success && int.TryParse(match.Groups["line"].Value, out var line) ? line : null,
        };
    }

    /// <summary>连接串行化门闩（引用计数为 0 时可回收）。</summary>
    private sealed class ConnectionGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References;
    }

    /// <summary>单个连接的事务上下文（连接 + 事务）。</summary>
    private sealed class TransactionContext
    {
        public DbConnection Connection { get; set; } = null!;

        public DbTransaction Transaction { get; set; } = null!;

        public string DatabaseName { get; init; } = string.Empty;
    }
}

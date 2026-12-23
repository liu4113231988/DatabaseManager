using System.IO;
using Microsoft.Data.Sqlite;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 查询历史服务实现：SQLite 存储（Profiles/query-history.db3），上限 500 条，收藏项不参与裁剪。
/// 不迁移旧 JSON 文件（query-history.json 直接忽略）。
/// </summary>
public class DefaultQueryHistoryService : IQueryHistoryService
{
    private const int MaxEntries = 500;
    private const int MaxSqlLength = 64 * 1024;

    private static readonly object FileLock = new();

    private readonly string _connectionString;

    public DefaultQueryHistoryService() : this(Path.Combine(AppContext.BaseDirectory, "Profiles")) { }

    internal DefaultQueryHistoryService(string dir)
    {
        Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dir, "query-history.db3"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString();

        EnsureTable();
    }

    public void Add(QueryHistoryEntry entry)
    {
        if (entry is null)
        {
            return;
        }

        if (entry.SqlText is { Length: > MaxSqlLength })
        {
            entry.SqlText = entry.SqlText[..MaxSqlLength];
        }

        lock (FileLock)
        {
            try
            {
                using var connection = OpenConnection();
                using var tx = connection.BeginTransaction();
                using var insert = connection.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO QueryHistory (Time, ConnectionName, Database, SqlText, IsSuccess, RowCount, ElapsedMilliseconds, ErrorMessage, IsFavorite)
                    VALUES (@time, @connectionName, @database, @sqlText, @isSuccess, @rowCount, @elapsed, @errorMessage, @isFavorite);
                    SELECT last_insert_rowid();
                    """;
                insert.Parameters.AddWithValue("@time", entry.Time);
                insert.Parameters.AddWithValue("@connectionName", entry.ConnectionName ?? string.Empty);
                insert.Parameters.AddWithValue("@database", entry.Database ?? string.Empty);
                insert.Parameters.AddWithValue("@sqlText", entry.SqlText ?? string.Empty);
                insert.Parameters.AddWithValue("@isSuccess", entry.IsSuccess ? 1 : 0);
                insert.Parameters.AddWithValue("@rowCount", entry.RowCount);
                insert.Parameters.AddWithValue("@elapsed", entry.ElapsedMilliseconds);
                insert.Parameters.AddWithValue("@errorMessage", (object?)entry.ErrorMessage ?? DBNull.Value);
                insert.Parameters.AddWithValue("@isFavorite", entry.IsFavorite ? 1 : 0);

                long id = Convert.ToInt64(insert.ExecuteScalar());
                TrimExcessEntries(connection, tx);
                tx.Commit();
                entry.Id = id;
            }
            catch
            {
                // 写入失败（磁盘只读等）时忽略，不影响查询主流程。
            }
        }
    }

    public void Update(QueryHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (FileLock)
        {
            using var connection = OpenConnection();
            using var tx = connection.BeginTransaction();
            using var update = connection.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE QueryHistory SET IsFavorite = @favorite WHERE Id = @id";
            update.Parameters.AddWithValue("@id", entry.Id);
            update.Parameters.AddWithValue("@favorite", entry.IsFavorite ? 1 : 0);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("记录已不存在，请刷新。");
            if (!entry.IsFavorite) TrimExcessEntries(connection, tx);
            tx.Commit();
        }
    }

    public IReadOnlyList<QueryHistoryEntry> GetRecent(int maxCount = 200)
        => ReadPage("", false, null, Math.Max(1, maxCount), default);

    public IReadOnlyList<QueryHistoryEntry> ReadPage(string filter, bool favoritesOnly, long? beforeId, int limit, CancellationToken token)
    {
        var result = new List<QueryHistoryEntry>();
        token.ThrowIfCancellationRequested();
        if (limit <= 0) return result;
        // Each read owns its connection and SQLite snapshot. Don't hold the global writer
        // lock while filtering SQL text, which would block unrelated query completions.
        using var connection = OpenConnection();
        using var select = connection.CreateCommand();
        var conditions = new List<string>();
        if (beforeId.HasValue)
        {
            conditions.Add("Id < @before");
            select.Parameters.AddWithValue("@before", beforeId.Value);
        }
        if (favoritesOnly) conditions.Add("IsFavorite = 1");
        if (!string.IsNullOrEmpty(filter))
        {
            connection.CreateFunction<string?, bool>("history_matches", value =>
            {
                token.ThrowIfCancellationRequested();
                return value?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;
            });
            conditions.Add("(history_matches(ConnectionName) OR history_matches(SqlText))");
        }
        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        select.CommandText = "SELECT Id, Time, ConnectionName, Database, SqlText, IsSuccess, RowCount, ElapsedMilliseconds, ErrorMessage, IsFavorite FROM QueryHistory"
            + where + " ORDER BY Id DESC LIMIT @limit";
        select.Parameters.AddWithValue("@limit", limit);
        using var reader = select.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new QueryHistoryEntry
            {
                Id = reader.GetInt64(0),
                Time = reader.GetDateTime(1),
                ConnectionName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                Database = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                SqlText = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                IsSuccess = !reader.IsDBNull(5) && reader.GetInt64(5) != 0,
                RowCount = reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
                ElapsedMilliseconds = reader.IsDBNull(7) ? 0 : reader.GetInt64(7),
                ErrorMessage = reader.IsDBNull(8) ? null : reader.GetString(8),
                IsFavorite = !reader.IsDBNull(9) && reader.GetInt64(9) != 0,
            });
        }

        return result;
    }

    public void Clear(bool includeFavorites = true)
    {
        lock (FileLock)
        {
            using var connection = OpenConnection();
            using var delete = connection.CreateCommand();
            delete.CommandText = includeFavorites ? "DELETE FROM QueryHistory" : "DELETE FROM QueryHistory WHERE IsFavorite = 0";
            delete.ExecuteNonQuery();
        }
    }

    /// <summary>建库建表（幂等）。</summary>
    private void EnsureTable()
    {
        try
        {
            using var connection = OpenConnection();
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS QueryHistory (
                    Id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                    Time               TEXT    NOT NULL,
                    ConnectionName     TEXT    NOT NULL DEFAULT '',
                    Database           TEXT    NOT NULL DEFAULT '',
                    SqlText            TEXT    NOT NULL DEFAULT '',
                    IsSuccess          INTEGER NOT NULL DEFAULT 0,
                    RowCount           INTEGER NOT NULL DEFAULT 0,
                    ElapsedMilliseconds INTEGER NOT NULL DEFAULT 0,
                    ErrorMessage       TEXT,
                    IsFavorite         INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS IX_QueryHistory_Id_Favorite ON QueryHistory (Id, IsFavorite);
                CREATE INDEX IF NOT EXISTS IX_QueryHistory_Favorite_Id ON QueryHistory(IsFavorite, Id);
                """;
            create.ExecuteNonQuery();
        }
        catch
        {
            // 建表失败时忽略：后续操作会再次尝试。
        }
    }

    /// <summary>裁剪超出上限的记录：只删除最旧的非收藏项，收藏项不参与裁剪。</summary>
    private static void TrimExcessEntries(SqliteConnection connection, SqliteTransaction tx)
    {
        using var delete = connection.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = """
            DELETE FROM QueryHistory WHERE IsFavorite = 0 AND Id <= (
                SELECT Id FROM QueryHistory WHERE IsFavorite = 0 ORDER BY Id DESC LIMIT 1 OFFSET @keep
            )
            """;
        delete.Parameters.AddWithValue("@keep", MaxEntries);
        delete.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}

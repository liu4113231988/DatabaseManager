using System.Data;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.Core;
using DatabaseManager.AppCore.Services;
using DatabaseManager.Core.Model;
using Microsoft.Data.Sqlite;

internal static class DataCompareSqlChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "dbm-compare-sql-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string sourcePath = Path.Combine(directory, "source.db");
        string targetPath = Path.Combine(directory, "target.db");

        try
        {
            await using (var source = Open(sourcePath))
            await using (var target = Open(targetPath))
            {
                await ExecAsync(source, """
                    CREATE TABLE "order details" (
                        "key id" TEXT NOT NULL,
                        "group id" INTEGER NOT NULL,
                        "value" TEXT NULL,
                        PRIMARY KEY ("key id", "group id")
                    );
                    INSERT INTO "order details" VALUES ('O''Neil', 1, 'source');
                    INSERT INTO "order details" VALUES ('SOURCE''ONLY', 3, 'source-only');
                    CREATE TABLE null_key (id TEXT PRIMARY KEY, value TEXT);
                    INSERT INTO null_key VALUES (NULL, 'a');
                    INSERT INTO null_key VALUES (NULL, 'b');
                    """);
                await ExecAsync(target, """
                    CREATE TABLE "order details" (
                        "key id" TEXT NOT NULL,
                        "group id" INTEGER NOT NULL,
                        "value" TEXT NULL,
                        PRIMARY KEY ("key id", "group id")
                    );
                    INSERT INTO "order details" VALUES ('O''Neil', 1, 'target');
                    INSERT INTO "order details" VALUES ('DELETE''ME', 2, 'target-only');
                    """);
                for (int i = 0; i < 104; i++)
                    await ExecAsync(target, $"INSERT INTO \"order details\" VALUES ('PAGE{i:D3}', 9, 'page');");
            }

            var sourceProfile = new DatabaseManager.AppCore.Models.ConnectionItem
            {
                DatabaseType = "Sqlite", Database = sourcePath, Name = "source"
            };
            var targetProfile = new DatabaseManager.AppCore.Models.ConnectionItem
            {
                DatabaseType = "Sqlite", Database = targetPath, Name = "target"
            };
            var compareService = new DatabaseManager.AppCore.Services.DefaultCompareService();
            var results = await compareService.CompareDataAsync(sourceProfile, targetProfile,
                new[] { new TableSelection("order details", null) });
            Check(results.Count == 1, "The quoted composite-key table should be compared.");
            Check(results[0].DifferentCount == 1 && results[0].OnlyInTargetCount == 105 && results[0].OnlyInSourceCount == 1,
                $"Unexpected comparison categories: different={results[0].DifferentCount}, target-only={results[0].OnlyInTargetCount}, source-only={results[0].OnlyInSourceCount}.");

            var secondPage = await compareService.GetTableDataAsync(sourceProfile, targetProfile, results[0].Detail,
                "OnlyInTarget", 100, 2);
            Check(secondPage.Data.Rows.Count == 5,
                $"Only-in-target page 2 should return 5 rows, actual {secondPage.Data.Rows.Count}.");

            var syncService = new DatabaseManager.AppCore.Services.DefaultSyncScriptService();
            var syncScripts = await syncService.GenerateDataSyncScriptsAsync(sourceProfile, targetProfile, results);
            string syncSql = string.Join(Environment.NewLine, syncScripts.Select(item => item.SqlText));
            Check(syncSql.Contains("\"order details\"", StringComparison.Ordinal)
                && syncSql.Contains("\"key id\"", StringComparison.Ordinal)
                && syncSql.Contains("'O''Neil'", StringComparison.Ordinal),
                $"Sync SQL must quote table/key columns and escape quotes:\n{syncSql}");

            var execution = await syncService.ExecuteScriptsAsync(targetProfile, syncScripts);
            Check(execution.IsSuccess, execution.Message);
            await using (var targetConnection = Open(targetPath))
            {
                Check(await CountAsync(targetConnection, "SELECT COUNT(*) FROM \"order details\" WHERE \"key id\" = 'O''Neil' AND \"value\" = 'source';") == 1,
                    "The generated UPDATE should match the composite key and update the intended row.");
                Check(await CountAsync(targetConnection, "SELECT COUNT(*) FROM \"order details\" WHERE \"key id\" = 'DELETE''ME';") == 0,
                    "The generated DELETE should remove only the target-only row.");
                Check(await CountAsync(targetConnection, "SELECT COUNT(*) FROM \"order details\" WHERE \"key id\" = 'SOURCE''ONLY' AND \"value\" = 'source-only';") == 1,
                    "The generated INSERT should copy the source-only row.");
            }

            var rollbackScripts = await syncService.GenerateDataRollbackScriptsAsync(sourceProfile, targetProfile, results);
            string rollbackSql = string.Join(Environment.NewLine, rollbackScripts.Select(item => item.SqlText));
            Check(rollbackSql.Contains("INSERT INTO", StringComparison.Ordinal)
                && rollbackSql.Contains("DELETE FROM", StringComparison.Ordinal),
                $"Rollback should restore changed rows and remove source-only rows:\n{rollbackSql}");
            var rollbackExecution = await syncService.ExecuteScriptsAsync(targetProfile, rollbackScripts);
            Check(rollbackExecution.IsSuccess, rollbackExecution.Message);

            await using (var targetConnection = Open(targetPath))
            {
                Check(await CountAsync(targetConnection, "SELECT COUNT(*) FROM \"order details\" WHERE \"key id\" = 'O''Neil' AND \"value\" = 'target';") == 1,
                    "Rollback should restore the pre-sync target value.");
                Check(await CountAsync(targetConnection, "SELECT COUNT(*) FROM \"order details\" WHERE \"key id\" = 'DELETE''ME';") == 1,
                    "Rollback should restore the deleted target-only row.");
                Check(await CountAsync(targetConnection, "SELECT COUNT(*) FROM \"order details\" WHERE \"key id\" = 'SOURCE''ONLY';") == 0,
                    "Rollback should remove the row inserted by synchronization.");
            }

            var interpreter = new SqliteInterpreter(new ConnectionInfo { Database = sourcePath },
                new DbInterpreterOption { QuoteAndQualifyExportIdentifiers = true, TreatBytesAsHexStringForFile = true });
            var keyTable = new DataTable();
            keyTable.Columns.Add("key id", typeof(string));
            keyTable.Columns.Add("group id", typeof(long));
            var keyRow = keyTable.NewRow();
            keyRow["key id"] = "O'Neil";
            keyRow["group id"] = 1;
            keyTable.Rows.Add(keyRow);
            var where = DataCompare.GetKeyColumnWhereCondition(interpreter, keyTable.Rows.Cast<DataRow>().ToList(),
                new List<TableColumn>
                {
                    new() { Name = "key id", DataType = "TEXT" },
                    new() { Name = "group id", DataType = "INTEGER" },
                });
            await using (var connection = Open(sourcePath))
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT COUNT(*) FROM \"order details\" {where}";
                Check(Convert.ToInt64(await command.ExecuteScalarAsync()) == 1,
                    $"The generated composite-key predicate should be executable: {where}");
            }

            var nullKeys = new DataTable();
            nullKeys.Columns.Add("id", typeof(string));
            nullKeys.Rows.Add(DBNull.Value);
            bool rejectedNullKey = false;
            try
            {
                DataCompare.GetKeyColumnWhereCondition(interpreter, nullKeys.Rows.Cast<DataRow>().ToList(),
                    new List<TableColumn> { new() { Name = "id", DataType = "TEXT" } });
            }
            catch (InvalidOperationException)
            {
                rejectedNullKey = true;
            }
            Check(rejectedNullKey, "NULL keys must be rejected instead of producing predicates that match many rows.");

            await using (var sourceConnection = Open(sourcePath))
            await using (var targetConnection = Open(targetPath))
            {
                await ExecAsync(sourceConnection, """
                    CREATE TABLE missing_in_target(id INTEGER PRIMARY KEY, value TEXT);
                    CREATE TABLE no_key(id INTEGER, value TEXT);
                    CREATE TABLE different_key(id INTEGER PRIMARY KEY, value TEXT);
                    """);
                await ExecAsync(targetConnection, """
                    CREATE TABLE no_key(id INTEGER, value TEXT);
                    CREATE TABLE different_key(value TEXT PRIMARY KEY, id INTEGER);
                    """);
            }

            var incomplete = await compareService.CompareDataAsync(sourceProfile, targetProfile, new[]
            {
                new TableSelection("order details", null),
                new TableSelection("missing_in_target", null),
                new TableSelection("no_key", null),
                new TableSelection("different_key", null),
            });
            Check(incomplete.Count == 4, $"Every selected table should return a comparable or failed result, actual {incomplete.Count}.");
            Check(incomplete.Count(r => r.IsComparable) == 1 && incomplete.Count(r => !r.IsComparable) == 3,
                "Missing target tables and incompatible primary keys must be marked as failed instead of identical.");
            Check(incomplete.Single(r => r.TableName == "no_key").ComparisonError.Contains("没有主键", StringComparison.Ordinal)
                && incomplete.Single(r => r.TableName == "different_key").ComparisonError.Contains("主键", StringComparison.Ordinal),
                $"Failure reasons must identify the unsafe comparison: {string.Join(" | ", incomplete.Select(r => r.ComparisonError))}");

            bool syncRejected = false;
            try
            {
                await syncService.GenerateDataSyncScriptsAsync(sourceProfile, targetProfile, incomplete);
            }
            catch (InvalidOperationException ex)
            {
                syncRejected = ex.Message.Contains("未完成数据比较", StringComparison.Ordinal);
            }
            Check(syncRejected, "Script generation must reject a partially compared result even when another table has differences.");

            bool rollbackRejected = false;
            try
            {
                await syncService.GenerateDataRollbackScriptsAsync(sourceProfile, targetProfile, incomplete);
            }
            catch (InvalidOperationException ex)
            {
                rollbackRejected = ex.Message.Contains("未完成数据比较", StringComparison.Ordinal);
            }
            Check(rollbackRejected, "Rollback generation must reject incomplete comparison results.");

            var ambiguous = await compareService.CompareDataAsync(sourceProfile, targetProfile,
                new[] { new TableSelection("order details", "missing_schema") });
            Check(ambiguous.Count == 1 && !ambiguous[0].IsComparable,
                "An explicitly selected missing schema must not fall back to a same-name table or look like a zero-difference result.");

            var rollbackTable = new DataTable();
            rollbackTable.Columns.Add("id", typeof(string));
            rollbackTable.Columns.Add("note", typeof(string));
            rollbackTable.Columns.Add("payload", typeof(byte[]));
            var rollbackRow = rollbackTable.NewRow();
            rollbackRow["id"] = "actual-key";
            rollbackRow["note"] = DBNull.Value;
            rollbackRow["payload"] = new byte[] { 0x01, 0x02 };
            rollbackTable.Rows.Add(rollbackRow);
            var rollbackColumns = new List<TableColumn>
            {
                new() { Name = "id", DataType = "TEXT" },
                new() { Name = "note", DataType = "TEXT" },
                new() { Name = "payload", DataType = "BLOB" },
            };
            var rollbackStatement = DefaultSyncScriptService.BuildUpdateRestoreStatement(
                interpreter, DbScriptGeneratorHelper.GetDbScriptGenerator(interpreter),
                new Table { Name = "rollback_target" }, rollbackColumns, rollbackColumns,
                new List<TableColumn> { rollbackColumns[0] }, rollbackRow);
            Check(rollbackStatement.Contains("\"note\"=NULL", StringComparison.Ordinal)
                && rollbackStatement.Contains("\"payload\"=X'0102'", StringComparison.Ordinal)
                && rollbackStatement.Contains("\"id\" = 'actual-key'", StringComparison.Ordinal),
                $"Rollback UPDATE must render NULL, binary literals and the row's own key: {rollbackStatement}");

            Console.WriteLine("Data compare SQL checks passed: quoted keys, sync/rollback, incomplete comparisons and explicit failures.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static async Task ExecAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

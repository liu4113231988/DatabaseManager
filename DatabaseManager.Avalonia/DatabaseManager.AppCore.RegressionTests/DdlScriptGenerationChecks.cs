using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Services;
using Microsoft.Data.Sqlite;

internal static class DdlScriptGenerationChecks
{
    public static async Task RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "dbm-ddl-gen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "schema.db");

        try
        {
            await using (var connection = Open(path))
            {
                await ExecAsync(connection, """
                    CREATE TABLE "order details" (
                        "key id" TEXT NOT NULL,
                        "group" TEXT NOT NULL,
                        "value" TEXT NULL,
                        PRIMARY KEY ("key id")
                    );
                    CREATE INDEX "ix_order_details_group" ON "order details" ("group");
                    """);
            }

            var interpreter = new SqliteInterpreter(new ConnectionInfo { Database = path },
                new DbInterpreterOption { QuoteAndQualifyExportIdentifiers = true });
            var table = new Table { Name = "order details" };
            string quotedName = interpreter.GetQuotedDbObjectNameWithSchema(table);
            var columns = new List<TableColumn>
            {
                new() { Name = "key id", DataType = "TEXT" },
                new() { Name = "group", DataType = "TEXT" },
                new() { Name = "value", DataType = "TEXT", DefaultValue = "'none'" },
            };
            var primaryKey = new TablePrimaryKey
            {
                TableName = "order details",
                Columns = new List<IndexColumn> { new() { ColumnName = "key id", Order = 1 } },
            };

            string insert = DefaultDdlService.BuildInsertScript(interpreter, quotedName, columns);
            string update = DefaultDdlService.BuildUpdateScript(interpreter, quotedName, columns, new[] { primaryKey });
            string delete = DefaultDdlService.BuildDeleteScript(interpreter, quotedName, primaryKey);
            foreach (var (kind, script) in new[] { ("INSERT", insert), ("UPDATE", update) })
            {
                Check(script.Contains("\"group\"", StringComparison.Ordinal)
                    && script.Contains("\"key id\"", StringComparison.Ordinal)
                    && script.Contains("\"value\"", StringComparison.Ordinal),
                    $"{kind} template must quote every column identifier:\n{script}");
            }
            Check(delete.Contains("\"key id\"", StringComparison.Ordinal),
                $"DELETE template must quote the primary key column:\n{delete}");

            await using (var database = Open(path))
            {
                await ExecAsync(database, """CREATE TABLE odd(id INTEGER PRIMARY KEY, "a*/b" TEXT DEFAULT '/*note*/');""");
                var id = new TableColumn { Name = "id", IsIdentity = true };
                var oddColumns = new[] { id, new TableColumn { Name = "a*/b", DefaultValue = "'/*note*/'" } };
                var pk = new TablePrimaryKey { Columns = new() { new() { ColumnName = "id", Order = 1 } } };
                await ExecAsync(database, DefaultDdlService.BuildInsertScript(interpreter, "odd", oddColumns).Replace("?", "'one'"));
                await ExecAsync(database, DefaultDdlService.BuildUpdateScript(interpreter, "odd", oddColumns, new[] { pk })
                    .Replace("原值 */ ?", "原值 */ 1").Replace("?", "'two'"));
                using var read = database.CreateCommand();
                read.CommandText = """SELECT "a*/b" FROM odd WHERE id=1""";
                Check((string?)await read.ExecuteScalarAsync() == "two", "DML comments must preserve literal catalog text without interpreting it.");
                await ExecAsync(database, DefaultDdlService.BuildInsertScript(interpreter, "odd", new[] { id }));
                bool blocked = false;
                try { _ = DefaultDdlService.BuildUpdateScript(interpreter, "odd", new[] { id }, new[] { pk }); }
                catch (InvalidOperationException) { blocked = true; }
                Check(blocked, "Never suggest changing identity/primary key when no ordinary column is available.");
            }

            var create = await DefaultDdlService.BuildCreateTableScriptAsync(interpreter, table, columns);
            Check(create.IsSuccess && create.Script is { } createScript
                && createScript.Contains("ix_order_details_group", StringComparison.Ordinal)
                && createScript.Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase),
                $"CREATE TABLE script must include indexes and primary key:\n{create.Script}");

            var column = new TableColumn { Name = "group", DataType = "TEXT", IsNullable = false };
            string sqlServerAlter = ObjectTreeContextMenuBuilder.BuildColumnSqlTemplate(
                DatabaseType.SqlServer, "[dbo].[orders]", column,
                ObjectTreeContextMenuBuilder.ColumnSqlTemplateType.Alter);
            string mySqlAlter = ObjectTreeContextMenuBuilder.BuildColumnSqlTemplate(
                DatabaseType.MySql, "`orders`", column,
                ObjectTreeContextMenuBuilder.ColumnSqlTemplateType.Alter);
            string postgresAlter = ObjectTreeContextMenuBuilder.BuildColumnSqlTemplate(
                DatabaseType.Postgres, "\"orders\"", column,
                ObjectTreeContextMenuBuilder.ColumnSqlTemplateType.Alter);
            string sqliteAlter = ObjectTreeContextMenuBuilder.BuildColumnSqlTemplate(
                DatabaseType.Sqlite, "\"orders\"", column,
                ObjectTreeContextMenuBuilder.ColumnSqlTemplateType.Alter);
            string drop = ObjectTreeContextMenuBuilder.BuildColumnSqlTemplate(
                DatabaseType.MySql, "`orders`", column,
                ObjectTreeContextMenuBuilder.ColumnSqlTemplateType.Drop);

            Check(sqlServerAlter.Contains("ALTER COLUMN [group] TEXT NOT NULL;", StringComparison.Ordinal), sqlServerAlter);
            Check(mySqlAlter.Contains("MODIFY COLUMN `group` TEXT NOT NULL;", StringComparison.Ordinal), mySqlAlter);
            Check(postgresAlter.Contains("ALTER COLUMN \"group\" TYPE TEXT;", StringComparison.Ordinal), postgresAlter);
            Check(sqliteAlter.Contains("不支持直接修改列类型", StringComparison.Ordinal), sqliteAlter);
            Check(drop.Contains("DROP COLUMN `group`;", StringComparison.Ordinal), drop);

            Console.WriteLine("DDL script generation checks passed: quoted DML columns, full CREATE TABLE and dialect column templates.");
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

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

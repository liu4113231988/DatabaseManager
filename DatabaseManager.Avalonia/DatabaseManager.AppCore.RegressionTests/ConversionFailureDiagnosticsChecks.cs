using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using Microsoft.Data.Sqlite;

internal static class ConversionFailureDiagnosticsChecks
{
    public static async Task RunAsync()
    {
        const string badView = "CREATE VIEW [origin].[same] WITH SCHEMABINDING AS\r\n\r\n\r\nSELECT t.id FROM [origin].[t] AS t;";
        const string badProcedure = "CREATE PROCEDURE [origin].[same] AS BEGIN SELECT 42 AS result; END;";
        const string badFunction = "CREATE FUNCTION [origin].[same]() RETURNS DATETIMEOFFSET(6) AS BEGIN RETURN NULL; END;";
        var source = new SchemaInfo
        {
            Views = new()
            {
                new View { Schema = "other", Name = "same", Definition = "CREATE VIEW [other].[same] AS SELECT 17 AS value;" },
                new View { Schema = "origin", Name = "same", Definition = badView },
            },
            Procedures = new() { new Procedure { Schema = "origin", Name = "same", Definition = badProcedure } },
            Functions = new() { new Function { Schema = "origin", Name = "same", Definition = badFunction } },
        };

        var log = new Capture();
        using (var converter = MakeConverter(new SqlServerFixture(source), MakePostgres(), log, continueOnError: true))
        {
            var result = await converter.Convert(CancellationToken.None);
            Check(result.InfoType == DbConvertResultInfoType.Error, "Invalid routines and views should reject conversion.");
            Check(log.HasSource("视图 (View) [origin].[same]", badView), "View diagnostic lost the original, multiline DDL or source namespace.");
            Check(log.HasSource("存储过程 (Procedure) [origin].[same]", badProcedure), "Procedure diagnostic lost the original DDL.");
            Check(log.HasSource("函数 (Function) [origin].[same]", badFunction), "Function diagnostic lost the original DDL.");
            Check(!log.Items.Any(s => s.Contains("源对象：视图 (View) [other].[same]")), "The successful same-name view must not be reported.");
        }

        log = new Capture();
        using (var converter = MakeConverter(new SqlServerFixture(source), MakePostgres(), log))
        {
            converter.Option.ExecuteScriptOnTargetServer = true; // fail-fast, before touching the target
            try
            {
                await converter.Convert(CancellationToken.None);
                throw new InvalidOperationException("Expected the original script failure.");
            }
            catch (ScriptConvertException<View> ex)
            {
                Check(ex.Message.Contains("SCHEMABINDING"), "Original script failure was replaced.");
                Check(log.HasSource("视图 (View) [origin].[same]", badView), "Fail-fast conversion lost the source DDL.");
            }
        }

        var tableSource = new SchemaInfo
        {
            Tables = new() { new Table { Schema = "origin", Name = "measurements" } },
            TableColumns = new()
            {
                new TableColumn { Schema = "origin", TableName = "measurements", Name = "observed_at", DataType = "datetimeoffset", Scale = 6 },
            },
        };
        log = new Capture();
        using (var converter = MakeConverter(new SqlServerFixture(tableSource), MakePostgres(), log))
        {
            var result = await converter.Convert(CancellationToken.None);
            Check(result.InfoType == DbConvertResultInfoType.Error && result.Message.Contains("observed_at"), "Expected the table column mapping error.");
            Check(log.HasSource("表 (Table) [origin].[measurements]", "datetimeoffset(6)"), "Table diagnostic must use the source type and schema.");
            Check(log.Items.Any(s => s.Contains("按源库元数据重建，非原始文本")), "Reconstructed table DDL is not original text.");
        }

        var missing = new SchemaInfo { Views = new() { new View { Schema = "origin", Name = "inaccessible" } } };
        log = new Capture();
        using (var converter = MakeConverter(new SqlServerFixture(missing), MakePostgres(), log, continueOnError: true))
        {
            var result = await converter.Convert(CancellationToken.None);
            Check(result.InfoType == DbConvertResultInfoType.Error && log.HasSource("视图 (View) [origin].[inaccessible]", "不可用"),
                "Missing source definitions should be explicit.");
        }

        await CheckTargetExecutionFailureAsync(editedPreview: false);
        await CheckTargetExecutionFailureAsync(editedPreview: true);
        await CheckAppDataFailureAsync();
        Console.WriteLine("Conversion failure diagnostics passed: original view/function/procedure DDL, table DDL fallback, missing metadata and target execution.");
    }

    private static async Task CheckTargetExecutionFailureAsync(bool editedPreview)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dbm-ddl-diagnostic-{Guid.NewGuid():N}.db");
        const string badDdl = "CREATE VIEW \"broken_view\" AS\n\nSELECT FROM;";
        string sourceDdl = editedPreview ? "CREATE VIEW \"broken_view\" AS SELECT 1 AS id;" : badDdl;
        try
        {
            using (var connection = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ConnectionString))
                await connection.OpenAsync();

            var target = new SqliteInterpreter(new ConnectionInfo { Database = path }, new DbInterpreterOption());
            var fixture = new SqliteFixture(new SchemaInfo
            {
                Views = new() { new View { Name = "broken_view", Definition = sourceDdl } },
            });
            var log = new Capture();
            using var converter = MakeConverter(fixture, target, log);
            converter.Option.ExecuteScriptOnTargetServer = true;
            converter.Option.NeedPreview = false;
            converter.Option.UseTransaction = true;
            converter.Option.SplitScriptsToExecute = true;
            var edited = editedPreview
                ? new SchemaInfo { Views = new() { new View { Name = "broken_view", Definition = badDdl } } }
                : null;
            var result = await converter.Convert(CancellationToken.None, targetSchemaInfo: edited);
            Check(result.InfoType == DbConvertResultInfoType.Error, "SQLite should reject the invalid target DDL.");
            Check(log.HasSource("视图 (View) broken_view", sourceDdl),
                "Target execution failure did not include the original source DDL: " + string.Join("\n", log.Items));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task CheckAppDataFailureAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"dbm-data-diagnostic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var source = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder, "source.db") };
        var target = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder, "target.db") };
        const string original = "CREATE TABLE data_probe (\n  id INTEGER\n)";
        async Task InitializeAsync(string path, string sql)
        {
            using var connection = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path }.ConnectionString);
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        try
        {
            await InitializeAsync(source.Database, original + "; INSERT INTO data_probe VALUES (-1);");
            await InitializeAsync(target.Database, "CREATE TABLE data_probe (id INTEGER CHECK (id > 0));");
            var liveLog = new List<string>();
            var result = await new DefaultConvertService().ConvertAsync(source, target, ConvertMode.Data,
                new ConvertOptions { UseTransaction = true }, liveLog.Add);
            bool IsSourceDdl(string line) =>
                line.StartsWith("源对象：表 (Table) data_probe", StringComparison.Ordinal)
                && line.Contains("源对象原始 DDL：", StringComparison.Ordinal)
                && line.Contains(original, StringComparison.Ordinal);
            Check(result.ResultType == ConvertResultType.Error, "The destination CHECK should reject the row.");
            Check(result.Logs.Any(IsSourceDdl) && liveLog.Any(IsSourceDdl),
                "The app did not expose the source table's native DDL for a data-copy failure: " + string.Join("\n", result.Logs));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private static DbInterpreter MakePostgres() =>
        DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres, new ConnectionInfo(), new DbInterpreterOption());

    private static DbConverter MakeConverter(DbInterpreter source, DbInterpreter target, Capture log, bool continueOnError = false)
    {
        var converter = new DbConverter(new DbConveterInfo { DbInterpreter = source }, new DbConveterInfo { DbInterpreter = target });
        converter.Option.GenerateScriptMode = GenerateScriptMode.Schema;
        converter.Option.ExecuteScriptOnTargetServer = false;
        converter.Option.CreateSchemaIfNotExists = false;
        converter.Option.ContinueWhenErrorOccurs = continueOnError;
        converter.Option.NeedPreview = true;
        converter.Option.SchemaMappings.Add(new SchemaMappingInfo { SourceSchema = "origin", TargetSchema = "destination" });
        converter.Subscribe(log);
        return converter;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SqlServerFixture(SchemaInfo info) : SqlServerInterpreter(new ConnectionInfo(), new DbInterpreterOption())
    {
        public override Task<SchemaInfo> GetSchemaInfoAsync(SchemaInfoFilter filter = null!) => Task.FromResult(info);
        public override Task<List<UserDefinedType>> GetUserDefinedTypesAsync(SchemaInfoFilter filter = null!) => Task.FromResult(new List<UserDefinedType>());
    }

    private sealed class SqliteFixture(SchemaInfo info) : SqliteInterpreter(new ConnectionInfo(), new DbInterpreterOption())
    {
        public override Task<SchemaInfo> GetSchemaInfoAsync(SchemaInfoFilter filter = null!) => Task.FromResult(info);
    }

    private sealed class Capture : IObserver<FeedbackInfo>
    {
        internal List<string> Items { get; } = new();
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(FeedbackInfo value) => Items.Add(value.Message);

        internal bool HasSource(string identity, string ddl) =>
            Items.Any(log => log.StartsWith("源对象：" + identity, StringComparison.Ordinal)
                && log.Contains(ddl, StringComparison.Ordinal));
    }
}

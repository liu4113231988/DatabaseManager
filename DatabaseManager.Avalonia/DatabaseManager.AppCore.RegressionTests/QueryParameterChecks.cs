using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.ViewModels;

internal static class QueryParameterChecks
{
    public static void Run()
    {
        var tab = new QueryTabViewModel(new DefaultQueryService(new QueryExecutionChecks.Connections()))
        {
            ParametersEnabled = true,
        };
        const string sql = "SELECT @p, :q, 'keep @p', -- @p\n 42";

        string nulls = tab.ApplyParameters(sql);
        Check(nulls == "SELECT NULL, NULL, 'keep @p', -- @p\n 42",
            "New parameters must default to SQL NULL and leave literals/comments untouched:\n" + nulls);

        var p = tab.Parameters.Single(item => item.Name == "p");
        p.IsNull = false;
        Check(tab.ApplyParameters(sql).StartsWith("SELECT '', NULL,", StringComparison.Ordinal),
            "Unchecking NULL with an empty value must produce an empty string literal.");

        p.Value = "NULL";
        Check(!p.IsNull && tab.ApplyParameters(sql).StartsWith("SELECT 'NULL',", StringComparison.Ordinal),
            "Entering NULL text must produce the string literal 'NULL', not SQL NULL.");

        p.Value = "42";
        Check(tab.ApplyParameters(sql).StartsWith("SELECT 42,", StringComparison.Ordinal),
            "Numeric values must stay unquoted.");

        p.Value = "O'Neil";
        Check(tab.ApplyParameters(sql).StartsWith("SELECT 'O''Neil',", StringComparison.Ordinal),
            "Quotes in string values must be escaped.");

        var q = tab.Parameters.Single(item => item.Name == "q");
        q.Value = "text";
        Check(tab.ApplyParameters(sql).Contains(", 'text',", StringComparison.Ordinal),
            "Entering a value must automatically clear the NULL flag.");

        CheckDialect("Postgres", "SELECT :p::text, $$:q @p$$, ARR[:p]",
            """SELECT E'C:\\O''Neil'::text, $$:q @p$$, ARR[E'C:\\O''Neil']""");
        CheckDialect("MySql", "SELECT :p, `@p` # :q\n",
            "SELECT CONVERT(X'433A5C4F274E65696C' USING utf8mb4), `@p` # :q\n");
        CheckDialect("SqlServer", "SELECT @@ROWCOUNT, [a]]:p], @p",
            """SELECT @@ROWCOUNT, [a]]:p], N'C:\O''Neil'""");
        p.Value = "４２";
        Check(tab.ApplyParameters("SELECT @p") == "SELECT '４２'", "Non-ASCII digits must remain text.");
        p.Value = "42\n";
        Check(tab.ApplyParameters("SELECT @p") == "SELECT '42\n'", "Trailing newline must not be lost.");
        CheckRealQueryAsync().GetAwaiter().GetResult();
        CheckPostgresAsync().GetAwaiter().GetResult();
        Console.WriteLine("Query parameter checks passed: explicit NULL, dialect literals/operators and real SQLite results.");
    }

    private static void CheckDialect(string dialect, string input, string expected)
    {
        var profile = new ConnectionItem { Id = "parameters", Name = "parameters", DatabaseType = dialect };
        var service = new DefaultQueryService(new QueryExecutionChecks.Connections(profile));
        service.NotifyConnected(profile);
        var tab = new QueryTabViewModel(service) { ConnectionName = profile.Name, ParametersEnabled = true };
        tab.Parameters.Add(new() { Name = "p", Value = @"C:\O'Neil" });
        var actual = tab.ApplyParameters(input);
        Check(actual == expected && tab.Parameters.Count == 1, $"{dialect} parameter expansion: {actual}");
    }

    private static async Task CheckRealQueryAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dbm-params-{Guid.NewGuid():N}.db");
        try
        {
            File.WriteAllBytes(path, []);
            var profile = new ConnectionItem { Id = "parameters", Name = "parameters", DatabaseType = "Sqlite", Database = path };
            var service = new DefaultQueryService(new QueryExecutionChecks.Connections(profile));
            service.NotifyConnected(profile);
            var tab = new QueryTabViewModel(service) { ConnectionName = profile.Name, ParametersEnabled = true };
            tab.Parameters.Add(new() { Name = "v", Value = @"C:\O'Neil" });
            tab.Parameters.Add(new() { Name = "z", IsNull = false });
            tab.Parameters.Add(new() { Name = "s", Value = "42\n" });
            await tab.ExecuteWithSqlAsync("SELECT @v AS v, :z AS z, @unset IS NULL AS n, typeof(@s) AS t, @s AS s");
            var row = tab.Rows.Single().CaptureValues().ToArray();
            Check(row.Select(x => x?.ToString()).SequenceEqual(new[] { @"C:\O'Neil", "", "1", "text", "42\n" }),
                "The query command must preserve literal data and SQL NULL on a live SQLite connection.");
            await service.CloseConnectionAsync(profile.Name);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
    }

    private static async Task CheckPostgresAsync()
    {
        var cs = Environment.GetEnvironmentVariable("DBSMOKE_CONNSTR");
        if (string.IsNullOrWhiteSpace(cs)) return;
        var profile = new ConnectionItem { Id = "parameters", Name = "parameters", DatabaseType = "Postgres" };
        var service = new DefaultQueryService(new QueryExecutionChecks.Connections(profile));
        service.NotifyConnected(profile);
        var tab = new QueryTabViewModel(service) { ConnectionName = profile.Name };
        const string value = @"测量\O'Neil";
        tab.Parameters.Add(new() { Name = "v", Value = value });
        var sql = tab.ApplyParameters("SELECT @v::text, $body$@v$body$, (ARRAY[:v])[1]");
        await using var pg = new Npgsql.NpgsqlConnection(cs);
        await pg.OpenAsync();
        foreach (var mode in new[] { "on", "off" })
        {
            await using var tx = await pg.BeginTransactionAsync();
            await using var setup = new Npgsql.NpgsqlCommand($"SET LOCAL standard_conforming_strings = {mode}", pg, tx);
            await setup.ExecuteNonQueryAsync();
            await using var query = new Npgsql.NpgsqlCommand(sql, pg, tx);
            await using (var reader = await query.ExecuteReaderAsync())
                Check(await reader.ReadAsync() && reader.GetString(0) == value && reader.GetString(1) == "@v" && reader.GetString(2) == value,
                    "PostgreSQL text, cast, dollar literal and array parameter must round trip under both session modes.");
            await tx.RollbackAsync();
        }
        Console.WriteLine("Query parameter PostgreSQL live checks passed: standard_conforming_strings on and off.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

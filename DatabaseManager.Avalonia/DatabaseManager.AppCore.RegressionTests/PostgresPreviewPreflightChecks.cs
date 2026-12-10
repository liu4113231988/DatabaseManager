using DatabaseConverter.Core;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using Npgsql;

internal static class PostgresPreviewPreflightChecks
{
    public static async Task RunAsync()
    {
        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is not { Length: > 0 } connectionString)
            return;

        var config = new NpgsqlConnectionStringBuilder(connectionString);
        var connInfo = new ConnectionInfo
        {
            Database = config.Database,
            Server = config.Host,
            Port = config.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            UserId = config.Username,
            Password = config.Password,
            UseSsl = config.SslMode == SslMode.Require
        };
        var interpreter = new PostgresInterpreter(connInfo, new DbInterpreterOption());
        string schema = "preview_probe_" + Guid.NewGuid().ToString("N")[..12];
        string elsewhere = schema + "_other";

        await using var connection = new NpgsqlConnection(config.ConnectionString);
        await connection.OpenAsync();
        async Task<object?> Sql(string statement)
        {
            await using var command = new NpgsqlCommand(statement, connection);
            return await command.ExecuteScalarAsync();
        }

        bool originalSkip = DbInterpreter.Setting.NotCreateIfExists;
        try
        {
            await Sql($"""
                CREATE SCHEMA {schema}; CREATE SCHEMA {elsewhere};
                CREATE TABLE {schema}."Notes"(id integer);
                INSERT INTO {schema}."Notes" VALUES (42);
                CREATE VIEW {schema}."Readings" AS SELECT 7 AS id;
                CREATE SEQUENCE {schema}."Seq";
                CREATE TABLE {elsewhere}."Notes"(id integer);
                """);

            var plan = new SchemaInfo();
            plan.Tables.Add(new Table { Schema = schema, Name = "Notes" });
            plan.Tables.Add(new Table { Schema = schema, Name = "notes" }); // Different case.
            plan.Views.Add(new View { Schema = elsewhere, Name = "Readings" }); // Different schema.
            plan.Views.Add(new View { Schema = schema, Name = "Readings" });
            plan.Sequences.Add(new Sequence { Schema = schema, Name = "Seq" });
            Task<IReadOnlyList<string>> Preview() =>
                DbConverter.PreviewPostgresTargetConflictsAsync(interpreter, plan, CancellationToken.None);

            DbInterpreter.Setting.NotCreateIfExists = false;
            var conflicts = await Preview();
            Check(conflicts.Count == 3 &&
                conflicts.Any(c => c.Contains($"\"{schema}\".\"Notes\"") && c.Contains("a table")) &&
                conflicts.Any(c => c.Contains($"\"{schema}\".\"Readings\"") && c.Contains("a view")) &&
                conflicts.Any(c => c.Contains($"\"{schema}\".\"Seq\"") && c.Contains("a sequence")),
                "Only exact PostgreSQL schema+name matches should conflict with the translated preview.");

            DbInterpreter.Setting.NotCreateIfExists = true;
            Check((await Preview()).Count == 0, "Skip existing should suppress only same-kind relation conflicts.");
            plan.Sequences.Add(new Sequence { Schema = elsewhere, Name = "Notes" }); // Existing table, but planned sequence.
            conflicts = await Preview();
            Check(conflicts.Count == 1 && conflicts[0].Contains($"\"{elsewhere}\".\"Notes\"") && conflicts[0].Contains("a table"),
                "Skip existing must not suppress a collision with a different kind of relation.");
            Check(Equals(42, await Sql($"""SELECT id FROM {schema}."Notes";""")) &&
                  Equals(7, await Sql($"""SELECT id FROM {schema}."Readings";""")) &&
                  await Sql($"""SELECT to_regclass('{schema}.notes')::text;""") is DBNull &&
                  await Sql($"""SELECT to_regclass('{elsewhere}."Readings"')::text;""") is DBNull,
                  "Preview must not create, replace, or write to existing relations.");

            // DbConnector captured the original database at interpreter construction. A changed
            // expected database deliberately simulates a server/session routing mismatch.
            connInfo.Database = schema;
            bool mismatchRejected = false;
            try { await Preview(); }
            catch (NotSupportedException ex) when (ex.Message.Contains($"selected target is '{schema}'"))
            { mismatchRejected = true; }
            Check(mismatchRejected, "The database reported by the live session must equal the expected target.");
        }
        finally
        {
            DbInterpreter.Setting.NotCreateIfExists = originalSkip;
            await Sql($"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP SCHEMA IF EXISTS {elsewhere} CASCADE;");
        }

        Console.WriteLine("PostgreSQL target preview preflight passed: exact identities, skip policy, target database verification and no writes.");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }
}

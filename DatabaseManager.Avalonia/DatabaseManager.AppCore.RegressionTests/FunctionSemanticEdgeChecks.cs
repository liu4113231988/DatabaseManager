using DatabaseInterpreter.Model;
using Microsoft.Data.Sqlite;
using Npgsql;

internal static partial class ScriptFidelityChecks
{

    private static void CheckFunctionSemanticEdges()
    {
        string nested = Translate(DatabaseType.Oracle, DatabaseType.MySql,
            "CREATE OR REPLACE VIEW v AS SELECT DECODE(NVL(status, 0), 1, DECODE(kind, 'x', 'a', 'b'), 'z') AS s FROM acc");
        Assert(nested.Contains("CASE IFNULL", StringComparison.OrdinalIgnoreCase) && !nested.Contains("DECODE(", StringComparison.OrdinalIgnoreCase), nested);
        AssertRejected(DatabaseType.Oracle, DatabaseType.Postgres,
            "CREATE OR REPLACE VIEW v AS SELECT DECODE(SQRT(val), NULL, 1, NULL, 2) AS r FROM acc", "safely repeat");
        string singleMonth = Translate(DatabaseType.MySql, DatabaseType.SqlServer, "CREATE VIEW v AS SELECT DATE_FORMAT(dt, '%c') AS x FROM acc");
        Assert(singleMonth.Contains("N'%M', 'en-US'", StringComparison.Ordinal), singleMonth);
        const string nullableDecode = "CREATE OR REPLACE VIEW v AS SELECT DECODE(leftval, rightval, 'same', NULL, 'left null', 'other') AS verdict FROM acc";
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        using var command = sqlite.CreateCommand();
        command.CommandText = "CREATE TABLE acc(leftval INTEGER,rightval INTEGER); INSERT INTO acc VALUES(NULL,NULL),(NULL,2),(2,NULL),(5,5);";
        command.ExecuteNonQuery();
        command.CommandText = Translate(DatabaseType.Oracle, DatabaseType.Sqlite, nullableDecode);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT group_concat(verdict, '|') FROM v_acc";
        Assert((string?)command.ExecuteScalar() == "same|left null|other|same", "DECODE must match two NULLs, preserve branch order, and not equate nonnull/NULL.");
        AssertRejected(DatabaseType.MySql, DatabaseType.Sqlite, "CREATE VIEW v AS SELECT DATE_FORMAT(dt, '%f') AS x FROM acc", "no verified");
        AssertRejected(DatabaseType.MySql, DatabaseType.Sqlite, "CREATE VIEW v AS SELECT DATE_FORMAT(dt, '%y') AS x FROM acc", "no verified");
        AssertRejected(DatabaseType.MySql, DatabaseType.Postgres, "CREATE VIEW v AS SELECT DATE_FORMAT(dt, fmt) AS x FROM acc", "literal");
        AssertRejected(DatabaseType.MySql, DatabaseType.Postgres, "CREATE VIEW v AS SELECT GROUP_CONCAT(a,b SEPARATOR '|') AS x FROM acc", "no verified");
        AssertRejected(DatabaseType.Postgres, DatabaseType.SqlServer, "CREATE VIEW v AS SELECT STRING_AGG(DISTINCT name, '|') AS x FROM acc", "no verified");
        AssertRejected(DatabaseType.Postgres, DatabaseType.MySql, "CREATE VIEW v AS SELECT STRING_AGG(name, sep) AS x FROM acc", "no verified");
        const string orderSource = "CREATE VIEW v AS SELECT GROUP_CONCAT(name ORDER BY id DESC SEPARATOR '|') AS labels FROM acc";
        const string formatSource = "CREATE VIEW v AS SELECT DATE_FORMAT(dt, 'YYYY is %Y') AS fmt FROM acc";
        string pgAgg = Translate(DatabaseType.MySql, DatabaseType.Postgres, orderSource);
        string pgFormat = Translate(DatabaseType.MySql, DatabaseType.Postgres, formatSource);
        Assert(pgAgg.Contains(" ORDER BY ", StringComparison.OrdinalIgnoreCase) && !pgAgg.Contains(") ORDER BY", StringComparison.OrdinalIgnoreCase), pgAgg);
        Assert(pgFormat.Contains("\"YYYY is \"", StringComparison.Ordinal), pgFormat);

        // Only the opt-in disposable PostgreSQL fixture: hold all DDL in a rolled-back transaction.
        var pgConnection = Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES");
        if (string.IsNullOrWhiteSpace(pgConnection) || Environment.GetEnvironmentVariable("DBM_TEST_TEMP_DATABASES") != "1") return;
        using var pg = new NpgsqlConnection(pgConnection);
        pg.Open();
        using var tx = pg.BeginTransaction();
        using var pgCommand = pg.CreateCommand();
        pgCommand.Transaction = tx;
        string schema = "func_edge_" + Guid.NewGuid().ToString("N");
        pgCommand.CommandText = $"CREATE SCHEMA {schema}; SET LOCAL search_path TO {schema}; CREATE TABLE acc(id int,name text,dt timestamp); INSERT INTO acc VALUES (1,'a','2026-01-02'),(2,'b','2026-01-02'),(NULL,'z','2026-01-02')";
        pgCommand.ExecuteNonQuery();
        foreach (var (source, expected) in new[] { (orderSource, "b|a|z"), (formatSource, "YYYY is 2026") })
        {
            string ddl = Translate(DatabaseType.MySql, DatabaseType.Postgres, source, schema);
            pgCommand.CommandText = ddl;
            pgCommand.ExecuteNonQuery();
            pgCommand.CommandText = $"SELECT * FROM {schema}.v_acc LIMIT 1";
            Assert((string?)pgCommand.ExecuteScalar() == expected, $"Unexpected PostgreSQL result for {ddl}");
            pgCommand.CommandText = $"DROP VIEW {schema}.v_acc";
            pgCommand.ExecuteNonQuery();
        }
        tx.Rollback();
        Console.WriteLine("PostgreSQL real-engine aggregate NULL ordering and literal date formats passed.");
    }
}

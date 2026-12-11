using System.Reflection;
using System.Runtime.ExceptionServices;
using DatabaseManager.Profile.Manager;
using Microsoft.Data.Sqlite;

internal static class ProfileUpgradeChecks
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), $"dbm-profile-upgrade-{Guid.NewGuid():N}");
        try
        {
            var original = Prepare(Path.Combine(root, "legacy"));
            Seed(original, priorities: false);
            // Keep the WAL uncheckpointed while the upgrader runs.
            using (var writer = Open(original))
            {
                Exec(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
                Exec(writer, "UPDATE PersonalSetting SET LockPassword='wal-committed';");
                Check(File.Exists(original + "-wal"), "The fixture must have committed data in WAL.");
                Check(Initialize(Path.Combine(root, "legacy")) == original, "The same profile remains in use.");
            }

            using (var connection = Open(original))
            {
                Check(Scalar(connection, "SELECT Version FROM VersionInfo") == "1.1", "The profile version advances.");
                Check(Scalar(connection, """
                    SELECT a.Password || ':' || c.Name || ':' || f.Password
                    FROM Account a JOIN "Connection" c ON a.Id=c.AccountId CROSS JOIN FileConnection f
                    WHERE a.Priority=0 AND c.Priority=0 AND f.Priority=0
                    """) == "secret:保存的连接:file-secret",
                    "Passwords, names, foreign-key links and new priority defaults must survive.");
                Check(Scalar(connection, """
                    SELECT group_concat(Hidden, ',') FROM
                    (SELECT Hidden FROM DatabaseVisibility ORDER BY Id)
                    """) == "1,0",
                    "Both legacy visibility values must be inverted correctly.");
                Check(Scalar(connection, "SELECT LockPassword FROM PersonalSetting") == "wal-committed",
                    "Committed settings in WAL must survive migration.");
            }
            string backup = Backups(original).Single();
            using (var connection = Open(backup))
            {
                Check(Scalar(connection, "SELECT Version FROM VersionInfo") == "1.0", "Backup must keep the old version.");
                Check(Scalar(connection, "SELECT LockPassword FROM PersonalSetting") == "wal-committed",
                    "The standalone backup must include committed WAL data.");
                Check(Scalar(connection, "SELECT Visible FROM DatabaseVisibility WHERE Id='a'") == "0",
                    "The backup must retain the original columns.");
            }
            Initialize(Path.Combine(root, "legacy"));
            Check(Backups(original).Length == 1, "Normal startup must not create another backup.");

            string interrupted = Prepare(Path.Combine(root, "failed"));
            Seed(interrupted, priorities: false);
            using (var connection = Open(interrupted))
            {
                Exec(connection, """
                    CREATE TRIGGER FailUpgrade BEFORE UPDATE ON VersionInfo
                    BEGIN SELECT RAISE(ABORT, 'fixture stop'); END;
                    """);
            }
            var prior = File.ReadAllBytes(interrupted);
            ExpectFailure(Path.Combine(root, "failed"));
            ExpectFailure(Path.Combine(root, "failed"));
            Check(prior.SequenceEqual(File.ReadAllBytes(interrupted)),
                "A failure after DDL and data changes must leave the original profile unchanged.");
            Check(Backups(interrupted).Length == 2, "Repeated failures must not overwrite previous backups.");
            using (var connection = Open(interrupted))
            {
                Check(Scalar(connection, "SELECT LockPassword FROM PersonalSetting") == "old-setting",
                    "The old settings must still be readable after rollback.");
                Exec(connection, "DROP TRIGGER FailUpgrade");
            }
            Initialize(Path.Combine(root, "failed"));
            Check(Backups(interrupted).Length == 3, "A retry after removal of the failure must succeed.");

            string transitional = Prepare(Path.Combine(root, "transitional"));
            Seed(transitional, priorities: true, version: "1.1");
            Initialize(Path.Combine(root, "transitional"));
            using (var connection = Open(transitional))
            {
                Check(Scalar(connection, "SELECT Priority FROM Account") == "7", "Early 1.1 priorities must not be reset.");
                Check(Scalar(connection, "SELECT Hidden FROM DatabaseVisibility WHERE Id='a'") == "1",
                    "Early 1.1 profiles with the old visibility column must also be fixed.");
            }

            string unknown = Prepare(Path.Combine(root, "unknown"));
            Seed(unknown, priorities: false, version: "2.0");
            prior = File.ReadAllBytes(unknown);
            ExpectFailure(Path.Combine(root, "unknown"));
            Check(prior.SequenceEqual(File.ReadAllBytes(unknown)) && Backups(unknown).Length == 0,
                "A newer or unknown database must not be downgraded.");

            string parallel = Prepare(Path.Combine(root, "parallel"));
            Seed(parallel, priorities: false);
            var upgrades = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(() => Initialize(Path.Combine(root, "parallel")))).ToArray();
            Task.WaitAll(upgrades);
            Check(Backups(parallel).Length == 1, "Only one concurrent startup may migrate an old profile.");
            using (var connection = Open(parallel))
            {
                Check(Scalar(connection, "SELECT Hidden FROM DatabaseVisibility WHERE Id='a'") == "1",
                    "Concurrent startups must not apply the visibility conversion twice.");
            }

            string fresh = Prepare(Path.Combine(root, "new"));
            var starts = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Initialize(Path.Combine(root, "new")))).ToArray();
            Task.WaitAll(starts);
            Check(starts.All(task => task.Result == fresh), "Concurrent first starts must resolve to the same profile.");
            Check(Directory.GetFiles(Path.GetDirectoryName(fresh)!).Length == 1, "No staging or backup files on first launch.");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static string Prepare(string root)
    {
        string relativeTemplate = Path.Combine("Config", "Template", "Data", "profiles.db3");
        string template = Path.Combine(root, relativeTemplate);
        Directory.CreateDirectory(Path.GetDirectoryName(template)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, relativeTemplate), template);
        string path = Path.Combine(root, "Profiles", "profiles.db3");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static void Seed(string path, bool priorities, string version = "1.0")
    {
        using var connection = Open(path, create: true);
        const string historicalSchema = """
            CREATE TABLE VersionInfo (Version TEXT NOT NULL);
            CREATE TABLE PersonalSetting (Id INTEGER PRIMARY KEY, LockPassword TEXT);
            CREATE TABLE Account (Id TEXT PRIMARY KEY NOT NULL, DatabaseType TEXT NOT NULL, Password TEXT);
            CREATE TABLE "Connection" (Id TEXT PRIMARY KEY NOT NULL, AccountId TEXT NOT NULL REFERENCES Account (Id) ON DELETE CASCADE,
                "Database" TEXT NOT NULL, Name TEXT NOT NULL, Visible INTEGER NOT NULL DEFAULT (1));
            CREATE TABLE FileConnection (Id TEXT PRIMARY KEY, DatabaseType TEXT NOT NULL, "Database" TEXT NOT NULL,
                HasPassword INTEGER NOT NULL, Password TEXT, Name TEXT NOT NULL);
            CREATE TABLE DatabaseVisibility (Id TEXT PRIMARY KEY NOT NULL, AccountId TEXT NOT NULL REFERENCES Account (Id) ON DELETE CASCADE,
                "Database" TEXT NOT NULL, Visible INTEGER NOT NULL);
            CREATE UNIQUE INDEX UK_DatabaseVisibility ON DatabaseVisibility (AccountId, "Database");
            INSERT INTO PersonalSetting VALUES (1, 'old-setting');
            INSERT INTO Account VALUES ('account', 'Postgres', 'secret');
            INSERT INTO "Connection" VALUES ('conn', 'account', 'first', '保存的连接', 1);
            INSERT INTO FileConnection VALUES ('file', 'Sqlite', 'local.db', 1, 'file-secret', 'Local');
            INSERT INTO DatabaseVisibility VALUES ('a','account','first',0),('b','account','second',1);
            """;
        Exec(connection, historicalSchema);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO VersionInfo VALUES ($version)";
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();
        if (priorities)
        {
            Exec(connection, """
                ALTER TABLE Account ADD COLUMN Priority INTEGER NOT NULL DEFAULT (0);
                ALTER TABLE "Connection" ADD COLUMN Priority INTEGER NOT NULL DEFAULT (0);
                ALTER TABLE FileConnection ADD COLUMN Priority INTEGER DEFAULT (0);
                UPDATE Account SET Priority=7;
                """);
        }
    }

    private static string Initialize(string root)
    {
        var manager = typeof(ProfileBaseManager).Assembly.GetType("DatabaseManager.Profile.Manager.ProfileDataManager", throwOnError: true)!;
        try
        {
            return (string)manager.GetMethod("Initialize", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [root])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException);
            throw;
        }
    }

    private static void ExpectFailure(string root)
    {
        try
        {
            Initialize(root);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("The profile upgrader unexpectedly succeeded.");
    }

    private static string[] Backups(string path) => Directory.GetFiles(Path.GetDirectoryName(path)!, "profiles.db3.before-upgrade-*.bak");

    private static SqliteConnection Open(string path, bool create = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

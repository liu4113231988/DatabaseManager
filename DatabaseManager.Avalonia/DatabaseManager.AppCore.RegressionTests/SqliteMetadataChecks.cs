using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.Profile.Manager;
using DatabaseManager.Profile.Model;
using Microsoft.Data.Sqlite;
using System.Reflection;

internal static class SqliteMetadataChecks
{
    public static async Task RunAsync()
    {
        await VerifyMetadataAsync();
        await VerifyProfileStorageAsync();
        Console.WriteLine("SQLite metadata and profile storage checks passed.");
    }

    private static async Task VerifyMetadataAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dbm-metadata-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE parent (id INTEGER PRIMARY KEY);
                    CREATE TABLE child (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        parent_id INTEGER NOT NULL REFERENCES parent(id) ON DELETE CASCADE,
                        amount NUMERIC(10, 2) DEFAULT 0,
                        doubled AS (amount * 2)
                    );
                    CREATE UNIQUE INDEX ix_child ON child (parent_id, amount);
                    CREATE VIEW child_view AS SELECT id, amount FROM child;
                    CREATE TRIGGER child_trigger AFTER INSERT ON child BEGIN SELECT NEW.id; END;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var options = new DbInterpreterOption();
            var interpreter = new SqliteInterpreter(new ConnectionInfo { Database = path, RequireExistingDatabase = true }, options);
            var tableFilter = new SchemaInfoFilter { TableNames = new[] { "child" } };
            Check((await interpreter.GetTablesAsync(tableFilter)).Single().Name == "child", "Table filters must preserve mapped names.");
            var columns = await interpreter.GetTableColumnsAsync(tableFilter);
            Check(columns.Select(c => c.Name).SequenceEqual(new[] { "id", "parent_id", "amount", "doubled" }), "Column order must follow SQLite metadata.");
            Check(columns[0].IsIdentity && !columns[1].IsNullable && columns[1].DefaultValue is null, "Identity and nullable column metadata must survive mapping.");
            Check(columns[2].Precision == 10 && columns[2].Scale == 2 && columns[2].DefaultValue == "0" && columns[3].IsComputed,
                "Decimal metadata, defaults and computed expressions must survive mapping.");
            Check((await interpreter.GetTablePrimaryKeyItemsAsync(tableFilter)).Single().ColumnName == "id", "Primary key column must survive mapping.");
            var foreignKey = (await interpreter.GetTableForeignKeyItemsAsync(tableFilter)).Single();
            Check(foreignKey.ColumnName == "parent_id" && foreignKey.ReferencedTableName == "parent" && foreignKey.ReferencedColumnName == "id"
                  && foreignKey.DeleteCascade && !foreignKey.UpdateCascade, "Foreign key relationships and cascades must survive mapping.");
            var indexes = (await interpreter.GetTableIndexItemsAsync(tableFilter)).Where(i => i.Name == "ix_child").ToList();
            Check(indexes.Select(i => i.ColumnName).SequenceEqual(new[] { "parent_id", "amount" }) && indexes.All(i => i.IsUnique),
                "Unique index columns must preserve their order.");
            Check((await interpreter.GetViewsAsync()).Single().Definition.Contains("SELECT id", StringComparison.Ordinal), "Detailed views must include SQL.");
            Check((await interpreter.GetTableTriggersAsync(tableFilter)).Single().TableName == "child", "Trigger table must survive mapping.");

            options.ObjectFetchMode = DatabaseObjectFetchMode.Simple;
            Check((await interpreter.GetViewsAsync()).Single().Definition is null && (await interpreter.GetTableTriggersAsync(tableFilter)).Single().Definition is null,
                "Simple metadata mode must omit view and trigger definitions.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task VerifyProfileStorageAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dbm-profile-mapping-{Guid.NewGuid():N}.db");
        var profileFile = typeof(ProfileBaseManager).GetProperty("ProfileDataFile", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? previousPath = profileFile.GetValue(null);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Config", "Template", "Data", "profiles.db3"), path);
            profileFile.SetValue(null, path);
            var original = new ConnectionProfileInfo
            {
                Name = "AOT profile ' fixture",
                DatabaseType = "MySql",
                Database = "sample",
                Server = "localhost",
                Port = "3306",
                UseSsl = true,
            };
            string id = await ConnectionProfileManager.Save(original, rememberPassword: false);
            var profile = await ConnectionProfileManager.GetProfileById(id)
                ?? throw new InvalidOperationException("Saved profile could not be read.");
            Check(profile.Name == original.Name && profile.Port == original.Port && profile.Visible && profile.UseSsl,
                "Stored profile must preserve text, numeric port and boolean fields.");
            var account = await AccountProfileManager.GetProfile(profile.AccountId);
            Check(account is not null && account.Server == original.Server && account.Password is null,
                "Stored account must preserve nullable fields.");
            Check(await ConnectionProfileManager.IsNameExisted(true, profile.AccountId, original.Name, null),
                "Profile lookup must bind a name containing a quote.");

            await VerifyConnectionAccountEditsAsync(path);

            string blocked = path + ".visuals";
            try
            {
                Directory.CreateDirectory(blocked); // A file cannot replace the directory.
                var visuals = new DefaultConnectionVisualService(blocked);
                var service = new ProfileDbConnectionService(visuals);
                var item = new ConnectionItem
                {
                    DatabaseType = "DuckDB",
                    Name = "readonly regression",
                    Database = "fixture.duckdb",
                    DuckDbReadOnly = true,
                    Group = "生产",
                    ColorTag = "#D81B60",
                };
                try
                {
                    await service.SaveAsync(item);
                    throw new InvalidOperationException("A sidecar write failure must not return a successful save.");
                }
                catch (PartialConnectionSaveException)
                {
                    Check(item.Id is not null && await ConnectionProfileManager.GetProfileById(item.Id) is not null,
                        "A partial save must retain the committed profile ID so a retry cannot duplicate it.");
                    Check(visuals.Find(item.Id) is null, "Failed writes must not update in-memory metadata.");
                }

                Directory.Delete(blocked);
                Check(await service.SaveAsync(item) == item.Id, "Retry must update the same connection.");
                var restored = new DefaultConnectionVisualService(blocked).Find(item.Id);
                Check(restored is { DuckDbReadOnly: true, Group: "生产", ColorTag: "#D81B60" },
                    "Read-only configuration and labels must survive a new service instance.");
                Check((await ConnectionProfileManager.GetProfiles("DuckDB")).Count() == 1,
                    "Retry must not create a duplicate connection.");

                const string invalid = "{ this file must not be discarded";
                File.WriteAllText(blocked, invalid);
                try
                {
                    visuals.Save(item.Id!, item.Name, "未保存", null);
                    throw new InvalidOperationException("Invalid existing JSON must block write instead of replacing it.");
                }
                catch (System.Text.Json.JsonException)
                {
                    Check(File.ReadAllText(blocked) == invalid && visuals.Find(item.Id)?.Group == "生产",
                        "The corrupt source bytes and previously loaded state must both be preserved.");
                }
            }
            finally
            {
                if (Directory.Exists(blocked)) Directory.Delete(blocked);
                if (File.Exists(blocked)) File.Delete(blocked);
            }
        }
        finally
        {
            profileFile.SetValue(null, previousPath);
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task VerifyConnectionAccountEditsAsync(string path)
    {
        string settings = path + ".account-test";
        try
        {
            var visuals = new DefaultConnectionVisualService(settings);
            var service = new ProfileDbConnectionService(visuals);
            var edited = new ConnectionItem
            {
                Name = "editable", DatabaseType = "Postgres", Server = "old.example.invalid",
                Port = "5432", Database = "one", UserId = "previous-user",
                Password = "fixture-previous", RememberPassword = true, UseSsl = true,
            };

            string editedId = (await service.SaveAsync(edited))!;
            string sharedAccount = (await service.GetConnectionByIdAsync(editedId))!.AccountId!;
            var other = edited.Clone();
            other.Id = null;
            other.AccountId = sharedAccount;
            other.Database = "two";
            other.Name = "sibling";
            string otherId = (await service.SaveAsync(other))!;

            edited = (await service.GetConnectionByIdAsync(editedId))!;
            edited.Name = "renamed only";
            await service.SaveAsync(edited);
            Check((await service.GetConnectionByIdAsync(editedId))!.AccountId == sharedAccount,
                "Renaming a connection must not split the shared account.");

            edited.Server = "new.example.invalid";
            edited.Port = "5433";
            edited.UserId = "new-user";
            edited.Password = "fixture-new";
            edited.UseSsl = false;
            Check(await service.SaveAsync(edited) == editedId, "Changing settings must retain connection identity.");

            var reopened = (await new ProfileDbConnectionService(new DefaultConnectionVisualService(settings))
                .GetConnectionByIdAsync(editedId))!;
            Check(reopened.Server == "new.example.invalid" && reopened.Port == "5433" &&
                reopened.UserId == "new-user" && reopened.Password == "fixture-new" && !reopened.UseSsl,
                "Reopening the saved connection must show the new endpoint and credentials.");
            Check(reopened.AccountId != sharedAccount && edited.AccountId == reopened.AccountId,
                "Only the edited connection should move to a new account.");
            var sibling = (await service.GetConnectionByIdAsync(otherId))!;
            Check(sibling.AccountId == sharedAccount && sibling.Server == "old.example.invalid" &&
                sibling.Port == "5432" && sibling.UserId == "previous-user" &&
                sibling.Password == "fixture-previous" && sibling.UseSsl,
                "The sibling connection must retain its original endpoint and credentials.");

            edited.RememberPassword = false;
            await service.SaveAsync(edited);
            var afterClear = (await service.GetConnectionByIdAsync(editedId))!;
            Check(afterClear.AccountId == edited.AccountId && afterClear.Password is null && !afterClear.RememberPassword,
                "Turning off remember password must clear it without replacing a private account.");

            // Force an error after a new account would have been written, but before re-linking.
            var alias = sibling.Clone();
            alias.Id = null;
            alias.Name = "rollback alias";
            var aliasId = (await service.SaveAsync(alias))!;
            using var sqlite = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            sqlite.Open();
            using var cmd = sqlite.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER fail_connection_save BEFORE UPDATE ON "Connection"
                WHEN NEW.Name='rollback probe' BEGIN SELECT RAISE(ABORT, 'test'); END;
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT count(*) FROM Account";
            long accounts = (long)cmd.ExecuteScalar()!;
            alias.Name = "rollback probe";
            alias.Server = "rolled-back.example.invalid";
            try
            {
                await service.SaveAsync(alias);
                throw new InvalidOperationException("The trigger must block the profile update.");
            }
            catch (SqliteException)
            {
                Check((long)cmd.ExecuteScalar()! == accounts, "An account created before a failed connection update must roll back.");
                Check((await service.GetConnectionByIdAsync(aliasId))!.Server == "old.example.invalid",
                    "The connection must still point to its original account after rollback.");
            }

            var missing = new ConnectionItem { Id = Guid.NewGuid().ToString(), DatabaseType = "Postgres", Name = "stale" };
            Check(await service.SaveAsync(missing) is null, "A stale edit must not recreate a deleted connection.");
        }
        finally
        {
            File.Delete(settings);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

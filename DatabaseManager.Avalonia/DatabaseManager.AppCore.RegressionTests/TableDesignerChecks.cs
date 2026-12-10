using Microsoft.Data.Sqlite;
using Npgsql;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class TableDesignerChecks
{
    public static async Task RunAsync()
    {
        VerifyColumnParser();
        VerifyInlineEditingModels();
        await VerifyViewModelNotificationsAsync();
        await VerifyValidationAndCapabilitiesAsync();
        await VerifyDataTypeOptionsAsync();
        VerifyExtendedColumnAttributes();
        VerifyIndexAndForeignKeyOptions();
        await VerifyExtendedValidationAndPartitionScriptAsync();
        await VerifyPartitionCapabilityAsync();
        VerifyNativeDefaultScripts();
        await VerifySqliteCreateAndUnsupportedAlterAsync();
        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } pg)
            await VerifyPostgresDesignSaveAsync(pg);
        Console.WriteLine("Table designer checks passed: column parsing, inline editing, validation, dialect capabilities, computed/charset/index/FK attributes, partition scripts and change tracking.");
    }

    private static void VerifyColumnParser()
    {
        var columns = TableDesignColumnParser.ParseColumns(" id, name ,id,，created_at ");
        Check(columns.SequenceEqual(new[] { "id", "name", "created_at" }),
            "Column parser must trim, deduplicate and accept Chinese commas.");
        var mappings = TableDesignColumnParser.ParseMappings("id=ref_id, name, id=other, =bad");
        Check(mappings.Count == 2
              && mappings[0].ColumnName == "id" && mappings[0].ReferencedColumnName == "ref_id"
              && mappings[1].ColumnName == "name" && mappings[1].ReferencedColumnName == "name",
            "Foreign key mapping parser must support omitted references and reject invalid/duplicate entries.");
        Check(TableDesignColumnParser.ToDisplay(mappings) == "id=ref_id, name=name",
            "Foreign key mapping display must be parseable again.");
    }

    private static void VerifyInlineEditingModels()
    {
        var key = new TableDesignKey();
        var keyEvents = new List<string>();
        key.PropertyChanged += (_, e) => keyEvents.Add(e.PropertyName ?? string.Empty);
        key.ColumnsDisplay = "id, name, id";
        Check(key.Columns.SequenceEqual(new[] { "id", "name" }), "Primary key columns must be editable inline.");
        Check(keyEvents.Contains("Columns") && keyEvents.Contains("ColumnsDisplay"),
            "Primary key inline edit must notify both Columns and ColumnsDisplay.");

        var index = new TableDesignIndex();
        index.ColumnsDisplay = "created_at, id";
        Check(index.ColumnsDisplay == "created_at, id" && index.Columns.Count == 2,
            "Index columns must be editable inline and preserve order.");

        var caseSensitiveKey = new TableDesignKey { NameComparer = StringComparer.Ordinal };
        caseSensitiveKey.ColumnsDisplay = "ID, id";
        Check(caseSensitiveKey.Columns.Count == 2,
            "Case-sensitive dialects must keep ID and id as distinct columns when editing inline.");

        var fk = new TableDesignForeignKey();
        fk.ColumnsDisplay = "user_id=id, tenant_id=tenant_id";
        Check(fk.Columns.Count == 2 && fk.Columns[0].ReferencedColumnName == "id",
            "Foreign key mappings must be editable inline.");
        fk.SelectLocalColumns(new[] { "region,code", "user_id" });
        Check(fk.Columns.Select(c => c.ColumnName).SequenceEqual(new[] { "region,code", "user_id" })
              && fk.Columns.Select(c => c.ReferencedColumnName).SequenceEqual(new[] { "region,code", "id" }),
            "Picking local columns must preserve existing references and keep selected identifiers intact.");
        fk.ColumnsDisplay = "user_id";
        Check(fk.ColumnsDisplay == "user_id=user_id", "Omitted reference column must default to the local column.");
    }

    private static async Task VerifyViewModelNotificationsAsync()
    {
        var stub = new DesignServiceStub();
        var vm = new TableDesignerViewModel(stub);
        bool loaded = await vm.LoadAsync("conn", "db", "orders", "public", isNew: false);
        Check(loaded && vm.Columns.Count == 1 && !vm.HasChanges,
            "Loading a table must succeed and reset the dirty flag.");
        Check(vm.PartitionSummary.Contains("分区", StringComparison.Ordinal),
            "Partition summary must be populated during load.");
        Check(vm.DataTypeOptions.Contains("numeric") && vm.DataTypeOptions.Contains("character varying")
              && !vm.DataTypeOptions.Any(name => name.Contains('[')),
            "Data type candidates must reuse the connection dialect specifications and exclude array types.");

        var loadedColumn = vm.Columns[0];
        Check(loadedColumn.MaxLength == 12 && loadedColumn.Precision == 18 && loadedColumn.Scale == 5,
            "Loading a table must not rewrite existing length/precision/scale values.");
        Check(!loadedColumn.SupportsLength && loadedColumn.SupportsPrecision && loadedColumn.SupportsScale,
            "Loaded columns must derive parameter availability from the data type specification.");

        var index = new TableDesignIndex { Name = "IX_orders" };
        vm.Indexes.Add(index);
        vm.HasChanges = false;
        index.ColumnsDisplay = "id, created_at";
        Check(vm.HasChanges, "Inline index column editing must mark the designer dirty.");

        var fk = new TableDesignForeignKey { Name = "FK_orders" };
        vm.ForeignKeys.Add(fk);
        vm.HasChanges = false;
        fk.ColumnsDisplay = "user_id=id";
        Check(vm.HasChanges, "Inline foreign key mapping editing must mark the designer dirty.");

        vm.PrimaryKey = new TableDesignKey { Name = "PK_orders" };
        vm.HasChanges = false;
        vm.PrimaryKey.ColumnsDisplay = "id";
        Check(vm.HasChanges, "Inline primary key editing must mark the designer dirty.");
    }

    private static async Task VerifyValidationAndCapabilitiesAsync()
    {
        var postgres = new TableDesignerViewModel(new DesignServiceStub());
        Check(await postgres.LoadAsync("conn", "db", "orders", "public", isNew: false),
            "Load for validation must succeed.");
        Check(postgres.CanEditTableComment && postgres.CanEditPrimaryKeyName,
            "Postgres must allow table comment and existing primary key rename.");

        var sqlServer = new TableDesignerViewModel(new DesignServiceStub("SqlServer"));
        Check(await sqlServer.LoadAsync("conn", "db", "orders", "public", isNew: false),
            "SQL Server load must succeed.");
        Check(sqlServer.CanEditTableComment && !sqlServer.CanEditPrimaryKeyName,
            "SQL Server supports table comments but must gate existing primary key rename in the designer.");
        sqlServer.ClearPrimaryKey();
        Check(sqlServer.CanEditPrimaryKeyName, "A recreated primary key must be nameable.");

        var sqlite = new TableDesignerViewModel(new DesignServiceStub("Sqlite"));
        await sqlite.LoadAsync("conn", "db", "orders", null, isNew: false);
        Check(!sqlite.CanEditTableComment, "SQLite must mark table comment as read-only.");

        var duplicate = new TableDesignerViewModel(new DesignServiceStub());
        await duplicate.LoadAsync("conn", "db", "orders", "public", isNew: false);
        duplicate.AddColumnCommand.Execute(null);
        duplicate.Columns[^1].Name = duplicate.Columns[0].Name;
        await duplicate.GeneratePreviewCommand.ExecuteAsync(null);
        Check(duplicate.StatusMessage.Contains("重复", StringComparison.Ordinal),
            "Duplicate column names must be rejected before script generation.");

        var badReference = new TableDesignerViewModel(new DesignServiceStub());
        await badReference.LoadAsync("conn", "db", "orders", "public", isNew: false);
        badReference.PrimaryKey = new TableDesignKey { Name = "PK_orders", Columns = new() { "missing" } };
        await badReference.GeneratePreviewCommand.ExecuteAsync(null);
        Check(badReference.StatusMessage.Contains("不存在的列", StringComparison.Ordinal),
            "Primary key columns must be validated against the column list.");
    }

    private static async Task VerifyDataTypeOptionsAsync()
    {
        var stub = new DesignServiceStub();
        var vm = new TableDesignerViewModel(stub);
        await vm.LoadAsync("conn", "db", "orders", "public", isNew: false);

        vm.AddColumnCommand.Execute(null);
        var column = vm.Columns[^1];
        Check(column.DataType == "character varying",
            "New columns must prefer a text type available in the current dialect.");
        Check(column.SupportsLength && column.MaxLength == 100 && !column.SupportsPrecision && !column.SupportsScale,
            "Text types must enable length and fill a reasonable default.");

        column.DataType = "numeric";
        Check(!column.SupportsLength && column.SupportsPrecision && column.SupportsScale
              && column.MaxLength is null && column.Precision == 38 && column.Scale == 4,
            "Switching to numeric must clear length and apply configured precision/scale defaults.");

        column.DataType = "integer";
        Check(!column.SupportsLength && !column.SupportsPrecision && !column.SupportsScale
              && column.MaxLength is null && column.Precision is null && column.Scale is null,
            "Switching to a type without arguments must clear unsupported values.");

        column.MaxLength = 42;
        column.Precision = 7;
        column.Scale = 2;
        column.DataType = "custom_biz_type";
        Check(column.SupportsLength && column.SupportsPrecision && column.SupportsScale
              && column.MaxLength == 42 && column.Precision == 7 && column.Scale == 2,
            "Custom types must remain editable and preserve manually entered values.");

        column.DataType = "character varying(50)";
        Check(column.DataType == "character varying" && column.MaxLength == 50,
            "Inline type with length must be normalized to avoid duplicate parentheses in generated DDL.");

        column.DataType = "numeric(10,3)";
        Check(column.DataType == "numeric" && column.Precision == 10 && column.Scale == 3,
            "Inline type with precision/scale must be normalized into parameter fields.");
    }

    private static void VerifyExtendedColumnAttributes()
    {
        var computed = new TableDesignColumn { ComputeExp = "price * qty", IsComputedPersisted = true, CharacterSet = "utf8mb4", Collation = "utf8mb4_bin" };
        Check(computed.IsComputed && computed.IsComputedPersisted && computed.CharacterSet == "utf8mb4"
              && computed.Collation == "utf8mb4_bin",
            "Computed expression, persistence and column charset/collation must be editable.");

        var indexed = new TableDesignIndex { Name = "IX_test" };
        indexed.DescendingDisplay = "id, created_at";
        indexed.IncludedColumnsDisplay = "label, note";
        Check(indexed.DescendingColumns.SetEquals(new[] { "id", "created_at" })
              && indexed.IncludedColumns.SequenceEqual(new[] { "label", "note" })
              && indexed.DescendingDisplay == "id, created_at"
              && indexed.IncludedColumnsDisplay == "label, note",
            "Index descending and included columns must round-trip through display strings.");
    }

    private static void VerifyIndexAndForeignKeyOptions()
    {
        var fk = new TableDesignForeignKey { Name = "FK_test" };
        fk.UpdateAction = "SET NULL";
        Check(fk.UpdateAction == "SET NULL" && !fk.UpdateCascade,
            "Referential action SET NULL must not be represented as cascade.");
        fk.DeleteAction = "CASCADE";
        Check(fk.DeleteAction == "CASCADE" && fk.DeleteCascade,
            "Referential action CASCADE must keep the cascade flag in sync.");
        fk.UpdateCascade = true;
        Check(fk.UpdateAction == "CASCADE", "Setting cascade flag must update the referential action.");
        fk.UpdateAction = "invalid action";
        Check(fk.UpdateAction == "NO ACTION", "Unknown referential actions must fall back to NO ACTION.");

        Check(TableDesignCapabilities.SupportsColumnCharset(DatabaseType.MySql)
              && !TableDesignCapabilities.SupportsColumnCharset(DatabaseType.Sqlite),
            "Column charset capability must be dialect-aware.");
        Check(TableDesignCapabilities.SupportsPartitionAlter(DatabaseType.Postgres)
              && !TableDesignCapabilities.SupportsPartitionAlter(DatabaseType.Sqlite),
            "Partition script editing must be gated by dialect.");

        var generator = DbScriptGeneratorHelper.GetDbScriptGenerator(
            DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption()));
        var index = new TableIndex
        {
            Name = "IX_orders", TableName = "orders",
            Columns = new List<IndexColumn>
            {
                new() { ColumnName = "tenant_id" },
                new() { ColumnName = "created_at", IsDesc = true },
                new() { ColumnName = "label", IsInclude = true },
            },
        };
        string indexSql = generator.AddIndex(index).Content;
        Check(indexSql.Contains("[created_at] DESC", StringComparison.Ordinal)
              && indexSql.Contains("INCLUDE ([label])", StringComparison.Ordinal),
            "Index script must render descending key and INCLUDE columns: " + indexSql);

        var fkModel = new TableForeignKey
        {
            Name = "FK_orders", TableName = "orders", ReferencedTableName = "customers",
            UpdateAction = "RESTRICT", DeleteAction = "SET NULL",
            Columns = new List<ForeignKeyColumn> { new() { ColumnName = "customer_id", ReferencedColumnName = "id" } },
        };
        string fkSql = generator.AddForeignKey(fkModel).Content;
        Check(fkSql.Contains("ON UPDATE RESTRICT", StringComparison.Ordinal)
              && fkSql.Contains("ON DELETE SET NULL", StringComparison.Ordinal),
            "Foreign key script must render full referential actions: " + fkSql);

        string oldStyle = generator.AddForeignKey(new TableForeignKey
        {
            Name = "FK_old", TableName = "orders", ReferencedTableName = "customers", DeleteCascade = true,
            Columns = new List<ForeignKeyColumn> { new() { ColumnName = "customer_id", ReferencedColumnName = "id" } },
        }).Content;
        Check(oldStyle.Contains("ON DELETE CASCADE", StringComparison.Ordinal)
              && !oldStyle.Contains("ON UPDATE", StringComparison.Ordinal),
            "Empty actions must preserve the legacy cascade behavior.");
    }

    private static async Task VerifyExtendedValidationAndPartitionScriptAsync()
    {
        var vm = new TableDesignerViewModel(new DesignServiceStub());
        Check(await vm.LoadAsync("conn", "db", "orders", "public", isNew: true),
            "New table load must succeed.");
        vm.Columns.Clear();
        vm.AddColumnCommand.Execute(null);
        vm.Columns[0].Name = "amount";
        vm.Columns[0].DataType = "integer";
        vm.Columns[0].ComputeExp = "1 + 2";
        vm.Columns[0].DefaultValue = "3";
        await vm.GeneratePreviewCommand.ExecuteAsync(null);
        Check(vm.StatusMessage.Contains("计算列", StringComparison.Ordinal),
            "Computed column with a default must be rejected during validation.");

        vm.Columns[0].DefaultValue = string.Empty;
        vm.Columns[0].ComputeExp = string.Empty;
        vm.IdentitySeed = -1;
        await vm.GeneratePreviewCommand.ExecuteAsync(null);
        Check(vm.StatusMessage.Contains("自增种子", StringComparison.Ordinal),
            "Invalid identity seed must be rejected for new tables.");

        vm.IdentitySeed = null;
        vm.AddColumnCommand.Execute(null);
        vm.Columns[1].Name = "tenant_id";
        vm.Columns[1].DataType = "integer";
        vm.Columns[1].CharacterSet = "utf8mb4'; DROP TABLE x--";
        await vm.GeneratePreviewCommand.ExecuteAsync(null);
        Check(vm.StatusMessage.Contains("字符集", StringComparison.Ordinal),
            "Character set with injected SQL must be rejected.");

        var existing = new TableDesignerViewModel(new DesignServiceStub());
        Check(await existing.LoadAsync("conn", "db", "orders", "public", isNew: false),
            "Existing table load must succeed.");
        Check(existing.IsPartitionDefinitionEditable,
            "Postgres partition definition must be editable for script execution.");
        existing.PartitionDefinition = "ALTER TABLE orders ADD PARTITION p_new VALUES LESS THAN (100);";
        await existing.ApplyPartitionScriptCommand.ExecuteAsync(null);
        Check(existing.StatusMessage.Contains("执行成功", StringComparison.Ordinal),
            "Partition script execution must report its result: " + existing.StatusMessage);
    }

    private static async Task VerifyPartitionCapabilityAsync()
    {
        var connectionService = new QueryExecutionChecks.Connections(new ConnectionItem
        {
            Name = "sqlite", DatabaseType = "Sqlite", Database = ":memory:",
        });
        var service = new DefaultTableDesignService(connectionService);
        var newTable = await service.LoadTableAsync("sqlite", "main", "orders", null, isNew: true);
        Check(newTable.IsSuccess && newTable.DatabaseType == "Sqlite",
            "Loading a table must report the connection database type for data type candidates.");
        var result = await service.LoadPartitionAsync("sqlite", "main", "orders", null);
        Check(result.IsSuccess && result.DatabaseType == "Sqlite"
              && result.Summary.Contains("暂不提供分区元数据读取", StringComparison.Ordinal),
            "Unsupported dialects must return a clear partition capability message without opening a connection.");
        Check(result.Items.Count == 0 && result.Definition.Length == 0,
            "Unsupported dialects must not fabricate partition definitions.");

        var missing = await service.LoadPartitionAsync("missing", "main", "orders", null);
        Check(!missing.IsSuccess && missing.ErrorMessage.Contains("未找到连接", StringComparison.Ordinal),
            "Missing connections must be reported before partition loading.");
    }

    private static void VerifyNativeDefaultScripts()
    {
        var table = new Table { Schema = "scope", Name = "test" };
        var sqlServer = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var oldCol = new TableDesignColumn { Name = "label", DataType = "nvarchar(30)", DefaultValue = "N'old'", DefaultConstraintName = "DF_custom]name" };
        var newCol = new TableDesignColumn { Name = "label", DataType = "nvarchar(30)", DefaultValue = "N'now;GO'", Comment = "注释;GO" };
        var statements = new List<string>();
        DefaultTableDesignService.BuildColumnChanges(sqlServer, statements, table, oldCol, newCol);
        Check(statements.Count == 3 && statements[0].Contains("DROP CONSTRAINT [DF_custom]]name]")
            && statements[1].Contains("DEFAULT (N'now;GO') FOR [label]")
            && statements[2].Contains("sp_updateextendedproperty") && statements[2].Contains("N'注释;GO'"),
            "SQL Server default change must preserve the actual constraint name, literal and separate comment DDL.");
        statements.Clear();
        newCol.Comment = "";
        newCol.DefaultValue = "";
        DefaultTableDesignService.BuildColumnChanges(sqlServer, statements, table, oldCol, newCol);
        Check(statements.Count == 1 && statements[0].Contains("DROP CONSTRAINT"),
            "Clearing a SQL Server default must remove only its constraint.");

        var mysql = DbInterpreterHelper.GetDbInterpreter(DatabaseType.MySql, new ConnectionInfo(), new DbInterpreterOption());
        statements.Clear();
        newCol.DefaultValue = "'now;again'";
        DefaultTableDesignService.BuildColumnChanges(mysql, statements, table, oldCol, newCol);
        Check(statements.Count == 1 && statements[0] == "ALTER TABLE `scope`.`test` ALTER COLUMN `label` SET DEFAULT 'now;again'",
            "A MySQL default-only change must not rebuild the column.");

        var oldSized = new TableDesignColumn
        {
            Name = "label", DataType = "nvarchar", MaxLength = 30,
            DefaultValue = "N'old'", DefaultConstraintName = "DF_keep",
        };
        var newSized = new TableDesignColumn
        {
            Name = "label", DataType = "nvarchar", MaxLength = 50,
            DefaultValue = "N'old'",
        };
        statements.Clear();
        DefaultTableDesignService.BuildColumnChanges(sqlServer, statements, table, oldSized, newSized);
        Check(statements.Count == 3
              && statements[0].Contains("DROP CONSTRAINT [DF_keep]", StringComparison.Ordinal)
              && statements[1].Contains("ALTER COLUMN", StringComparison.Ordinal)
              && statements[2].Contains("DEFAULT (N'old')", StringComparison.Ordinal),
            "SQL Server type change must drop and re-create an unchanged default constraint.");
    }

    private static async Task VerifySqliteCreateAndUnsupportedAlterAsync()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(folder.FullName, "design.db");
            using (File.Create(file)) { }
            var service = new DefaultTableDesignService(new QueryExecutionChecks.Connections(new ConnectionItem
            {
                Name = "sqlite-design", DatabaseType = "Sqlite", Database = file,
            }));
            var design = new TableDesignInfo
            {
                Name = "items", IsNew = true, Columns =
                [
                    new() { Name = "id", DataType = "integer" },
                    new() { Name = "label", DataType = "text", DefaultValue = "'alpha;beta'" },
                ],
            };
            var created = await service.SaveAsync("sqlite-design", file, design);
            Check(created.IsSuccess, "SQLite create with semicolon in default must succeed: " + created.ErrorMessage);
            await using var db = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
            await db.OpenAsync();
            await using var insert = new SqliteCommand("INSERT INTO items(id) VALUES (1) RETURNING label", db);
            Check((string?)await insert.ExecuteScalarAsync() == "alpha;beta", "SQLite must retain the default literal unchanged.");
            var loaded = await service.LoadTableAsync("sqlite-design", file, "items", null, false);
            Check(loaded.IsSuccess && loaded.Design.Columns.Count == 2, "SQLite table and exact columns must load: " + loaded.ErrorMessage);
            loaded.Design.Columns[0].DataType = "INTEGER";
            loaded.Design.Columns.Add(new() { Name = "note", DataType = "TEXT", DefaultValue = "'new;note'" });
            var add = await service.GenerateScriptsAsync("sqlite-design", file, loaded.Design);
            Check(add.IsSuccess && add.Statements.Count == 1 && add.Script.Contains("ADD"),
                "SQLite type letter case must not turn an ADD COLUMN into an unsupported ALTER: " + add.ErrorMessage);
            var saved = await service.SaveAsync("sqlite-design", file, loaded.Design);
            Check(saved.IsSuccess && saved.ScriptCount == 1, "SQLite ADD COLUMN with unchanged existing types must save.");
            loaded = await service.LoadTableAsync("sqlite-design", file, "items", null, false);
            loaded.Design.Columns[1].DefaultValue = "'different'";
            var preview = await service.GenerateScriptsAsync("sqlite-design", file, loaded.Design);
            Check(!preview.IsSuccess && preview.ErrorMessage.Contains("不会自动重建表"),
                "SQLite alteration must explicitly refuse to rebuild rather than claim no changes.");
            loaded = await service.LoadTableAsync("sqlite-design", file, "items", null, false);
            loaded.Design.Columns.Add(new() { Name = "draft", DataType = "TEXT" });
            preview = await service.GenerateScriptsAsync("sqlite-design", file, loaded.Design);
            Check(preview.IsSuccess && preview.HasScripts, "SQLite drift fixture must start with a valid preview.");
            await using var drift = new SqliteCommand("ALTER TABLE items ADD COLUMN external TEXT DEFAULT 'retained'", db);
            await drift.ExecuteNonQueryAsync();
            var stale = await service.SavePreviewAsync(preview);
            Check(!stale.IsSuccess && stale.ErrorMessage.Contains("表结构或连接已变化"),
                "SQLite must reject a stale, previously reviewed plan: " + stale.ErrorMessage);
            await using var preserved = new SqliteCommand("SELECT external FROM items WHERE id=1", db);
            Check((string?)await preserved.ExecuteScalarAsync() == "retained", "SQLite drift rejection must preserve data.");
            await using var notApplied = new SqliteCommand("SELECT count(*) FROM pragma_table_info('items') WHERE name='draft'", db);
            Check((long?)await notApplied.ExecuteScalarAsync() == 0, "No reviewed statement may execute against stale SQLite metadata.");

            var designer = new TableDesignerViewModel(service);
            Check(await designer.LoadAsync("sqlite-design", file, "items", null, isNew: false), "SQLite design VM must load the fresh baseline.");
            var vmColumn = new TableDesignColumn { Name = "draft", DataType = "TEXT", DefaultValue = "'first'" };
            designer.Columns.Add(vmColumn);
            await designer.GeneratePreviewCommand.ExecuteAsync(null);
            Check(designer.PreparedPreview is { HasScripts: true }, "The VM must expose the exact preview plan.");
            var approved = designer.PreparedPreview;
            vmColumn.DefaultValue = "'second'";
            await designer.SaveCommand.ExecuteAsync(approved);
            Check(designer.StatusMessage.Contains("重新生成预览") && (long?)await notApplied.ExecuteScalarAsync() == 0,
                "A changed draft must not save without fresh preview and confirmation.");
            await designer.GeneratePreviewCommand.ExecuteAsync(null);
            await designer.SaveCommand.ExecuteAsync(designer.PreparedPreview);
            await using var savedDraft = new SqliteCommand("SELECT draft FROM items WHERE id=1", db);
            Check((string?)await savedDraft.ExecuteScalarAsync() == "second", "A new VM preview can be applied and must contain the updated default.");

        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(true);
        }
    }

    private static async Task VerifyPostgresDesignSaveAsync(string connectionString)
    {
        var info = new NpgsqlConnectionStringBuilder(connectionString);
        var service = new DefaultTableDesignService(new QueryExecutionChecks.Connections(new ConnectionItem
        {
            Name = "pg-design", DatabaseType = "Postgres", Database = info.Database!,
            Server = info.Host!, Port = info.Port.ToString(), UserId = info.Username, Password = info.Password,
        }));
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync();
        async Task<object?> Sql(string text)
        {
            await using var cmd = new NpgsqlCommand(text, db);
            return await cmd.ExecuteScalarAsync();
        }

        string schema = "design_" + Guid.NewGuid().ToString("N")[..12], other = schema + "_other";
        try
        {
            await Sql($"CREATE SCHEMA {schema}; CREATE SCHEMA {other}; CREATE TABLE {schema}.items(id int CONSTRAINT items_pk PRIMARY KEY, label varchar(20) DEFAULT 'old'); " +
                $"CREATE TABLE {other}.items(id int, label varchar(20) DEFAULT 'untouched'); INSERT INTO {schema}.items VALUES (1, 'existing');");
            async Task<TableDesignInfo> Load()
            {
                var result = await service.LoadTableAsync("pg-design", info.Database!, "items", schema, false);
                Check(result.IsSuccess && result.Design.Columns.Count == 2, "Load exact PostgreSQL table: " + result.ErrorMessage);
                return result.Design;
            }

            var design = await Load();
            var clean = await service.GenerateScriptsAsync("pg-design", info.Database!, design);
            Check(clean.IsSuccess && !clean.HasScripts, "An unchanged table must not generate DDL.");
            var label = design.Columns.Single(c => c.Name == "label");
            label.MaxLength = 50;
            label.IsNullable = false;
            label.DefaultValue = "'新;值''引号'";
            label.Comment = "注释;保留 '引号'";
            design.Comment = "表;说明";
            var preview = await service.GenerateScriptsAsync("pg-design", info.Database!, design);
            Check(preview.IsSuccess && preview.Script.Contains($"\"{schema}\".\"items\"") && preview.Script.Contains("SET DEFAULT")
                && preview.Script.Contains("SET NOT NULL") && preview.Script.Contains("TYPE") && preview.Script.Contains("COMMENT ON COLUMN"),
                "PostgreSQL preview must include every changed property with explicit schema: " + preview.ErrorMessage + preview.Script);
            Check((string?)await Sql($"INSERT INTO {schema}.items(id) VALUES (2) RETURNING label") == "old", "Preview must not write.");
            var saved = await service.SaveAsync("pg-design", info.Database!, design);
            Check(saved.IsSuccess && saved.ScriptCount >= 5, "PostgreSQL save failed: " + saved.ErrorMessage);
            Check((string?)await Sql($"INSERT INTO {schema}.items(id) VALUES (3) RETURNING label") == "新;值'引号", "Changed default must take effect.");
            Check((string?)await Sql($"SELECT label FROM {schema}.items WHERE id=1") == "existing", "Existing data must not change.");
            Check((string?)await Sql($"INSERT INTO {other}.items(id) VALUES (1) RETURNING label") == "untouched", "Other schema must not change.");
            design = await Load();
            label = design.Columns.Single(c => c.Name == "label");
            Check(label.MaxLength == 50 && !label.IsNullable && label.Comment == "注释;保留 '引号'" && design.Comment == "表;说明", "Reload must show saved type, nullability and comments.");
            label.DefaultValue = " ";
            label.Comment = "";
            label.IsNullable = true;
            saved = await service.SaveAsync("pg-design", info.Database!, design);
            Check(saved.IsSuccess, "Removing default and comment failed: " + saved.ErrorMessage);
            Check(await Sql($"INSERT INTO {schema}.items(id) VALUES (4) RETURNING label") is DBNull, "Cleared default must produce NULL.");
            design = await Load();
            Check(design.Columns.Single(c => c.Name == "label").Comment == "", "Column comment must be cleared.");
            label = design.Columns.Single(c => c.Name == "label");
            label.DefaultValue = "upper('ab;cd')";
            saved = await service.SaveAsync("pg-design", info.Database!, design);
            Check(saved.IsSuccess && (string?)await Sql($"INSERT INTO {schema}.items(id) VALUES (5) RETURNING label") == "AB;CD",
                "SQL expression defaults must be executed as expressions, not quoted or split.");
            design = await Load();
            await Sql($"CREATE TABLE {other}.child(id int REFERENCES {schema}.items(id));");
            design.PrimaryKey!.Name = "items_pk_renamed";
            var renamed = await service.GenerateScriptsAsync("pg-design", info.Database!, design);
            Check(renamed.IsSuccess && renamed.Script.Contains("RENAME CONSTRAINT") && !renamed.Script.Contains("DROP"),
                "Primary key name edits must not drop references.");
            saved = await service.SaveAsync("pg-design", info.Database!, design);
            Check(saved.IsSuccess && (await Load()).PrimaryKey?.Name == "items_pk_renamed",
                "Primary key rename must retain child foreign key: " + saved.ErrorMessage);

            var beforePreview = await Load();
            beforePreview.Columns.Single(c => c.Name == "label").DefaultValue = "'blocked'";
            await Sql($"ALTER TABLE {schema}.items ADD COLUMN outside_editor text DEFAULT 'retained';");
            var stale = await service.GenerateScriptsAsync("pg-design", info.Database!, beforePreview);
            Check(!stale.IsSuccess && stale.Script.Length == 0 && stale.ErrorMessage.Contains("表结构或连接已变化"),
                "A default-only edit based on a stale draft must not propose DROP COLUMN.");

            var afterPreview = (await service.LoadTableAsync("pg-design", info.Database!, "items", schema, false)).Design;
            afterPreview.Columns.Single(c => c.Name == "label").DefaultValue = "'confirmed'";
            var reviewed = await service.GenerateScriptsAsync("pg-design", info.Database!, afterPreview);
            Check(reviewed.IsSuccess && !reviewed.Script.Contains("DROP"), "Only the intended default change may enter the reviewed plan.");
            await Sql($"ALTER TABLE {schema}.items ADD COLUMN added_after_preview integer DEFAULT 7;");
            saved = await service.SavePreviewAsync(reviewed);
            Check(!saved.IsSuccess && saved.ScriptCount == 0 && saved.ErrorMessage.Contains("表结构或连接已变化"),
                "Saving reviewed SQL must fail without changes when the table changed after preview: " + saved.ErrorMessage);
            Check((string?)await Sql($"SELECT outside_editor FROM {schema}.items WHERE id=1") == "retained"
                && (int?)await Sql($"SELECT added_after_preview FROM {schema}.items WHERE id=1") == 7
                && (string?)await Sql($"INSERT INTO {schema}.items(id) VALUES (6) RETURNING label") == "AB;CD",
                "Stale save may not drop concurrent columns or update the default.");

            var fresh = (await service.LoadTableAsync("pg-design", info.Database!, "items", schema, false)).Design;
            fresh.Columns.RemoveAll(c => c.Name == "added_after_preview");
            reviewed = await service.GenerateScriptsAsync("pg-design", info.Database!, fresh);
            Check(reviewed.IsSuccess && reviewed.Script.Contains("DROP COLUMN \"added_after_preview\""), "An intentional drop must still be previewed.");
            fresh.Columns.RemoveAll(c => c.Name == "outside_editor");
            saved = await service.SavePreviewAsync(reviewed);
            Check(saved.IsSuccess && saved.ScriptCount == 1
                && (string?)await Sql($"SELECT outside_editor FROM {schema}.items WHERE id=1") == "retained",
                "The reviewed plan must execute only its original DROP, not the later draft mutation: " + saved.ErrorMessage);

            await Sql($"CREATE TABLE {schema}.replace_me(id int);");
            var replacement = (await service.LoadTableAsync("pg-design", info.Database!, "replace_me", schema, false)).Design;
            replacement.Columns.Add(new() { Name = "draft", DataType = "int" });
            reviewed = await service.GenerateScriptsAsync("pg-design", info.Database!, replacement);
            Check(reviewed.IsSuccess && reviewed.HasScripts, "Replacement table test must have a valid plan.");
            await using (var held = await db.BeginTransactionAsync())
            {
                await using var lockCommand = new NpgsqlCommand($"LOCK TABLE {schema}.replace_me IN ACCESS SHARE MODE", db, held);
                await lockCommand.ExecuteNonQueryAsync();
                saved = await service.SavePreviewAsync(reviewed);
                Check(!saved.IsSuccess && saved.ErrorMessage.Contains("无法锁定"), "PostgreSQL save must fail closed if its DDL lock is unavailable.");
                await held.RollbackAsync();
            }
            await Sql($"DROP TABLE {schema}.replace_me; CREATE TABLE {schema}.replace_me(id int);");
            saved = await service.SavePreviewAsync(reviewed);
            Check(!saved.IsSuccess && saved.ErrorMessage.Contains("表结构或连接已变化"),
                "An identically shaped replacement must not inherit the original table's reviewed plan.");
        }
        finally
        {
            await Sql($"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP SCHEMA IF EXISTS {other} CASCADE;");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class DesignServiceStub : ITableDesignService
    {
        private readonly string _databaseType;

        public DesignServiceStub(string databaseType = "Postgres") => _databaseType = databaseType;

        public Task<TableDesignLoadResult> LoadTableAsync(
            string connectionName, string databaseName, string tableName, string? schema, bool isNew,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TableDesignLoadResult
            {
                IsSuccess = true,
                DatabaseType = _databaseType,
                Design = new TableDesignInfo
                {
                    DatabaseName = databaseName, Schema = schema, Name = tableName, IsNew = isNew,
                    Columns = new List<TableDesignColumn>
                    {
                        new() { Name = "amount", DataType = "numeric", MaxLength = 12, Precision = 18, Scale = 5 },
                    },
                    PrimaryKey = new TableDesignKey { Name = "PK_orders", Columns = new() { "amount" } },
                },
            });

        public Task<TablePartitionLoadResult> LoadPartitionAsync(
            string connectionName, string databaseName, string tableName, string? schema,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TablePartitionLoadResult
            {
                IsSuccess = true, DatabaseType = "Stub", Summary = "分区信息：测试桩", Definition = string.Empty,
            });

        public Task<TableDesignScriptResult> GenerateScriptsAsync(
            string connectionName, string databaseName, TableDesignInfo design,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TableDesignScriptResult { IsSuccess = true, Script = string.Empty });

        public Task<TableDesignSaveResult> SaveAsync(
            string connectionName, string databaseName, TableDesignInfo design,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TableDesignSaveResult { IsSuccess = true });

        public Task<TableDesignSaveResult> SavePreviewAsync(
            TableDesignScriptResult preview, CancellationToken cancellationToken = default)
            => Task.FromResult(new TableDesignSaveResult { IsSuccess = true });

        public Task<TableDesignSaveResult> ExecuteScriptAsync(
            string connectionName, string databaseName, string script,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TableDesignSaveResult { IsSuccess = true, ScriptCount = 1 });
    }
}

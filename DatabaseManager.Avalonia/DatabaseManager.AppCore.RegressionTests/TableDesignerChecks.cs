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
        VerifyPostgresCombinedColumnChanges();
        VerifyRenameTableScripts();
        VerifyCommentChanges();
        VerifyCharsetAndComputedChanges();
        VerifyPartitionDefinitionOrderAndLiterals();
        VerifyPartitionBoundaryMapper();
        await VerifySqliteCreateAndAlterAsync();
        await VerifySqliteRebuildAsync();
        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } pg)
            await VerifyPostgresDesignSaveAsync(pg);
        Console.WriteLine("Table designer checks passed: column parsing, inline editing, validation, dialect capabilities, computed/charset/index/FK attributes, SQLite table rebuild and partition scripts.");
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

    private static void VerifyPostgresCombinedColumnChanges()
    {
        var interpreter = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres,
            new ConnectionInfo(), new DbInterpreterOption());
        var generator = DbScriptGeneratorHelper.GetDbScriptGenerator(interpreter);
        var table = new Table { Schema = "scope", Name = "orders" };
        var oldColumn = new TableColumn
        {
            TableName = "orders", Schema = "scope", Name = "amount", DataType = "integer",
            IsNullable = true, DefaultValue = "1",
        };
        var newColumn = new TableColumn
        {
            TableName = "orders", Schema = "scope", Name = "amount", DataType = "bigint",
            IsNullable = false, DefaultValue = "2",
        };
        string sql = generator.AlterTableColumn(table, newColumn, oldColumn).Content;
        Check(sql.Contains("DROP DEFAULT", StringComparison.Ordinal)
            && sql.Contains("TYPE bigint", StringComparison.Ordinal)
            && sql.Contains("SET NOT NULL", StringComparison.Ordinal)
            && sql.Contains("SET DEFAULT 2", StringComparison.Ordinal)
            && sql.Split("ALTER TABLE \"scope\".\"orders\"", StringSplitOptions.None).Length == 5,
            $"PostgreSQL combined changes must emit every ordered action with schema qualification:\n{sql}");
        Check(!sql.Contains("ALTER TABLE \"orders\"", StringComparison.Ordinal),
            $"PostgreSQL ALTER must not fall back to an unqualified table name:\n{sql}");

        oldColumn.DefaultValue = "2";
        string sameDefaultTypeChange = generator.AlterTableColumn(table, newColumn, oldColumn).Content;
        Check(sameDefaultTypeChange.Contains("DROP DEFAULT", StringComparison.Ordinal)
            && sameDefaultTypeChange.Contains("SET DEFAULT 2", StringComparison.Ordinal),
            $"A default dropped for type conversion must be restored when its definition is unchanged:\n{sameDefaultTypeChange}");

        oldColumn.DataType = "bigint";
        oldColumn.IsNullable = false;
        oldColumn.DefaultValue = "1";
        string defaultOnly = generator.AlterTableColumn(table, newColumn, oldColumn).Content;
        Check(defaultOnly.Contains("SET DEFAULT 2", StringComparison.Ordinal)
            && !defaultOnly.Contains("TYPE", StringComparison.Ordinal)
            && !defaultOnly.Contains("NOT NULL", StringComparison.Ordinal),
            $"A non-empty default replacement must generate SET DEFAULT without unrelated actions:\n{defaultOnly}");

        var appScripts = new List<string>();
        var oldDesign = new TableDesignColumn
        {
            Name = "amount", DataType = "integer", IsNullable = true, DefaultValue = "1",
        };
        var newDesign = new TableDesignColumn
        {
            Name = "amount", DataType = "bigint", IsNullable = false, DefaultValue = "2",
        };
        DefaultTableDesignService.BuildColumnChanges(interpreter, appScripts, table, oldDesign, newDesign);
        Check(appScripts.Count == 4 && appScripts.Any(s => s.EndsWith("SET DEFAULT 2", StringComparison.Ordinal)),
            $"AppCore change detection must include default replacement and preserve all actions: {string.Join(" | ", appScripts)}");
    }

    private static void VerifyRenameTableScripts()
    {
        var table = new Table { Schema = "scope", Name = "orders" };
        foreach (var type in new[] { DatabaseType.Postgres, DatabaseType.KingbaseES, DatabaseType.Oracle })
        {
            var interpreter = DbInterpreterHelper.GetDbInterpreter(type, new ConnectionInfo(), new DbInterpreterOption());
            var generator = DbScriptGeneratorHelper.GetDbScriptGenerator(interpreter);
            string sql = generator.RenameTable(table, "renamed").Content;
            Check(sql == "ALTER TABLE \"scope\".\"orders\" RENAME TO \"renamed\";",
                $"{type} rename must be schema-qualified and use RENAME TO: {sql}");
        }

        var mysql = DbInterpreterHelper.GetDbInterpreter(DatabaseType.MySql, new ConnectionInfo(), new DbInterpreterOption());
        var mysqlGen = DbScriptGeneratorHelper.GetDbScriptGenerator(mysql);
        string mysqlSql = mysqlGen.RenameTable(table, "renamed").Content;
        Check(mysqlSql == "ALTER TABLE `scope`.`orders` RENAME TO `renamed`;",
            $"MySQL rename must qualify the schema and use RENAME TO: {mysqlSql}");

        var sqlite = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Sqlite, new ConnectionInfo(), new DbInterpreterOption());
        var sqliteGen = DbScriptGeneratorHelper.GetDbScriptGenerator(sqlite);
        string sqliteSql = sqliteGen.RenameTable(new Table { Name = "orders" }, "renamed").Content;
        Check(sqliteSql == "ALTER TABLE orders RENAME TO renamed;", $"SQLite rename: {sqliteSql}");

        // SQL Server sp_rename 字符串内的对象名与新名转义方式需实库确认，此处先锁定关键字段。
        var sqlServer = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var sqlServerGen = DbScriptGeneratorHelper.GetDbScriptGenerator(sqlServer);
        string ssSql = sqlServerGen.RenameTable(table, "renamed").Content;
        Check(ssSql.Contains("sp_rename") && ssSql.Contains("[scope].[orders]") && ssSql.Contains("renamed"),
            $"SQL Server rename must reference the schema-qualified object: {ssSql}");
    }

    private static void VerifyCommentChanges()
    {
        var table = new Table { Schema = "scope", Name = "items" };
        foreach (var type in new[] { DatabaseType.Postgres, DatabaseType.Oracle, DatabaseType.KingbaseES })
        {
            var interpreter = DbInterpreterHelper.GetDbInterpreter(type, new ConnectionInfo(), new DbInterpreterOption());
            var oldColumn = new TableDesignColumn { Name = "label", DataType = "varchar(30)", Comment = "old" };
            var newColumn = new TableDesignColumn { Name = "label", DataType = "varchar(30)", Comment = "new 'comment'" };
            var scripts = new List<string>();
            DefaultTableDesignService.BuildColumnChanges(interpreter, scripts, table, oldColumn, newColumn);
            Check(scripts.Count == 1 && scripts[0].StartsWith("COMMENT ON COLUMN", StringComparison.Ordinal)
                && scripts[0].Contains("new ''comment''", StringComparison.Ordinal) && scripts[0].Contains("scope", StringComparison.Ordinal),
                $"{type} comment updates must be emitted and escaped: {string.Join(" | ", scripts)}");
            newColumn.Comment = "";
            scripts.Clear();
            DefaultTableDesignService.BuildColumnChanges(interpreter, scripts, table, oldColumn, newColumn);
            Check(scripts.Count == 1 && scripts[0].EndsWith("IS NULL", StringComparison.Ordinal),
                $"{type} comment clearing must emit COMMENT ... IS NULL.");
        }

        var sqlServer = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var oldSqlServer = new TableDesignColumn { Name = "label", DataType = "nvarchar(30)", Comment = "old" };
        var newSqlServer = new TableDesignColumn { Name = "label", DataType = "nvarchar(30)", Comment = "new" };
        var sqlScripts = new List<string>();
        DefaultTableDesignService.BuildColumnChanges(sqlServer, sqlScripts, table, oldSqlServer, newSqlServer);
        Check(sqlScripts.Count == 1 && sqlScripts[0].Contains("sp_updateextendedproperty")
            && sqlScripts[0].Contains("sp_addextendedproperty"), "SQL Server comment update must add or update MS_Description.");
        newSqlServer.Comment = "";
        sqlScripts.Clear();
        DefaultTableDesignService.BuildColumnChanges(sqlServer, sqlScripts, table, oldSqlServer, newSqlServer);
        Check(sqlScripts.Count == 1 && sqlScripts[0].Contains("sp_dropextendedproperty"),
            "SQL Server comment clearing must drop the extended property.");

        var mysql = DbInterpreterHelper.GetDbInterpreter(DatabaseType.MySql, new ConnectionInfo(), new DbInterpreterOption());
        var oldMySql = new TableDesignColumn
        {
            Name = "label", DataType = "varchar(30)", NativeColumnType = "varchar(30)",
            ColumnExtra = "", IsNullable = true, Comment = "old",
        };
        var newMySql = new TableDesignColumn
        {
            Name = "label", DataType = "varchar(30)", NativeColumnType = "varchar(30)",
            ColumnExtra = "", IsNullable = true, Comment = "",
        };
        var mysqlScripts = new List<string>();
        DefaultTableDesignService.BuildColumnChanges(mysql, mysqlScripts, table, oldMySql, newMySql);
        Check(mysqlScripts.Count == 1 && mysqlScripts[0].Contains("MODIFY COLUMN")
            && mysqlScripts[0].Contains("COMMENT ''", StringComparison.Ordinal),
            $"MySQL comment clearing must use a complete column definition: {string.Join(" | ", mysqlScripts)}");
    }

    private static void VerifyCharsetAndComputedChanges()
    {
        var table = new Table { Schema = "scope", Name = "test" };
        var mysql = DbInterpreterHelper.GetDbInterpreter(DatabaseType.MySql, new ConnectionInfo(), new DbInterpreterOption());
        var oldColumn = new TableDesignColumn
        {
            Name = "label", DataType = "varchar", MaxLength = 30, NativeColumnType = "varchar(30)",
            CharacterSet = "utf8mb4", Collation = "utf8mb4_general_ci",
        };
        var newColumn = new TableDesignColumn
        {
            Name = "label", DataType = "varchar", MaxLength = 30, NativeColumnType = "varchar(30)",
            CharacterSet = "utf8mb4", Collation = "utf8mb4_0900_ai_ci",
        };
        var statements = new List<string>();
        DefaultTableDesignService.BuildColumnChanges(mysql, statements, table, oldColumn, newColumn);
        Check(statements.Count == 1 && statements[0].Contains("MODIFY COLUMN `label` varchar(30)")
            && statements[0].Contains("COLLATE `utf8mb4_0900_ai_ci`")
            && !statements[0].Contains("utf8mb4_general_ci"),
            "A collation-only edit must generate MODIFY COLUMN with the new collation: " + string.Join(";", statements));

        var postgres = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres, new ConnectionInfo(), new DbInterpreterOption());
        bool rejectedCharset = false;
        try
        {
            DefaultTableDesignService.BuildColumnChanges(postgres, new List<string>(), table, oldColumn, newColumn);
        }
        catch (NotSupportedException)
        {
            rejectedCharset = true;
        }
        Check(rejectedCharset, "Unsupported charset changes must be rejected instead of silently reporting no changes.");

        var computedOld = new TableDesignColumn { Name = "total", DataType = "numeric", ComputeExp = "price * qty" };
        var computedNew = new TableDesignColumn { Name = "total", DataType = "numeric", ComputeExp = "price * quantity" };
        bool rejectedComputed = false;
        try
        {
            DefaultTableDesignService.BuildColumnChanges(postgres, new List<string>(), table, computedOld, computedNew);
        }
        catch (NotSupportedException)
        {
            rejectedComputed = true;
        }
        Check(rejectedComputed, "Editing an existing computed expression must not be silently ignored.");
    }

    private static async Task VerifySqliteCreateAndAlterAsync()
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
            Check(loaded.Design.Columns[1].CanEditStructure && loaded.Design.Columns[1].CanEditDefault,
                "SQLite column attributes must be editable through table rebuild.");
            loaded.Design.Columns[1].DefaultValue = "'different'";
            var preview = await service.GenerateScriptsAsync("sqlite-design", file, loaded.Design);
            Check(preview.IsSuccess && preview.HasScripts
                && preview.Script.Contains("__dbm_rebuild_", StringComparison.OrdinalIgnoreCase),
                "SQLite column default change must generate a rebuild script instead of refusing: " + preview.ErrorMessage);
            var rebuilt = await service.SavePreviewAsync(preview);
            Check(rebuilt.IsSuccess && rebuilt.ScriptCount > 1,
                "SQLite column default change must execute through table rebuild: " + rebuilt.ErrorMessage);
            await using (var retained = new SqliteCommand("SELECT label FROM items WHERE id=1", db))
                Check((string?)await retained.ExecuteScalarAsync() == "alpha;beta",
                    "SQLite rebuild must retain existing rows and values.");
            await using (var inserted = new SqliteCommand("INSERT INTO items(id) VALUES (2) RETURNING label || ':' || note", db))
                Check((string?)await inserted.ExecuteScalarAsync() == "different:new;note",
                    "SQLite rebuild must apply the new column default to subsequent inserts.");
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

            var createVm = new TableDesignerViewModel(service);
            Check(await createVm.LoadAsync("sqlite-design", file, "created_items", null, isNew: true),
                "New-table designer should open an empty draft.");
            createVm.Columns.Add(new TableDesignColumn { Name = "id", DataType = "INTEGER" });
            createVm.Columns.Add(new TableDesignColumn { Name = "label", DataType = "TEXT" });
            await createVm.GeneratePreviewCommand.ExecuteAsync(null);
            await createVm.SaveCommand.ExecuteAsync(createVm.PreparedPreview);
            Check(!createVm.IsNew && createVm.Columns.Count == 2 && createVm.TableName == "created_items",
                $"Successful CREATE must reload the existing table instead of retaining new-table state: {createVm.StatusMessage}");

            createVm.Columns.Add(new TableDesignColumn { Name = "note", DataType = "TEXT" });
            await createVm.GeneratePreviewCommand.ExecuteAsync(null);
            Check(createVm.PreviewScript.Contains("ADD", StringComparison.OrdinalIgnoreCase)
                && !createVm.PreviewScript.TrimStart().StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase),
                $"A second save after CREATE must generate ALTER rather than duplicate CREATE. status={createVm.StatusMessage}; preview={createVm.PreviewScript}; prepared={createVm.PreparedPreview?.ErrorMessage}");
            await createVm.SaveCommand.ExecuteAsync(createVm.PreparedPreview);
            Check(!createVm.HasChanges && createVm.Columns.Count == 3, "The ALTER after CREATE should reload all three columns.");

            var noteColumn = createVm.Columns.Single(c => c.Name == "note");
            createVm.RemoveColumnCommand.Execute(noteColumn);
            await createVm.GeneratePreviewCommand.ExecuteAsync(null);
            Check(createVm.PreviewScript.Contains("ALTER TABLE \"created_items\" DROP COLUMN \"note\"", StringComparison.OrdinalIgnoreCase),
                $"DROP COLUMN must preserve table identity and quote the target: {createVm.PreviewScript}");
            await createVm.SaveCommand.ExecuteAsync(createVm.PreparedPreview);
            await using var columns = new SqliteCommand("SELECT COUNT(*) FROM pragma_table_info('created_items') WHERE name='note'", db);
            Check((long?)await columns.ExecuteScalarAsync() == 0 && createVm.Columns.Count == 2,
                $"DROP COLUMN should execute and reload the remaining table definition: {createVm.StatusMessage}");

            await using var renameData = new SqliteCommand("INSERT INTO created_items(id, label) VALUES (7, 'keep')", db);
            await renameData.ExecuteNonQueryAsync();
            createVm.TableName = "renamed_items";
            createVm.Columns.Add(new TableDesignColumn { Name = "after_rename", DataType = "TEXT" });
            await createVm.GeneratePreviewCommand.ExecuteAsync(null);
            Check(createVm.PreparedPreview is { HasScripts: true }
                && createVm.PreviewScript.Contains("RENAME TO", StringComparison.OrdinalIgnoreCase)
                && createVm.PreviewScript.Contains("ALTER TABLE renamed_items ADD", StringComparison.OrdinalIgnoreCase),
                $"Rename must retain the old baseline and target subsequent DDL at the new name: {createVm.StatusMessage}\n{createVm.PreviewScript}");
            await createVm.SaveCommand.ExecuteAsync(createVm.PreparedPreview);
            Check(createVm.TableName == "renamed_items" && createVm.Columns.Count == 3 && !createVm.HasChanges,
                $"Rename save should reload under the new table name: {createVm.StatusMessage}");
            await using var renamed = new SqliteCommand("SELECT label || ':' || COALESCE(after_rename, '') FROM renamed_items WHERE id=7", db);
            Check((string?)await renamed.ExecuteScalarAsync() == "keep:",
                "Table rename and simultaneous column addition must preserve existing rows.");

            createVm.TableName = "items";
            await createVm.GeneratePreviewCommand.ExecuteAsync(null);
            Check(createVm.PreparedPreview is null && createVm.StatusMessage.Contains("已存在", StringComparison.Ordinal),
                "Renaming onto an existing table must be rejected before any script can be saved.");

        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(true);
        }
    }

    private static void VerifyPartitionDefinitionOrderAndLiterals()
    {
        var interpreter = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var result = DefaultTableDesignService.BuildSqlServerPartitionDefinition(new SqlServerScriptGenerator(interpreter),
            new PartitionFunction { Name = "f]n", Type = "R", IsOnRight = true,
                DataTypeInfo = new PartitionFunctionDataTypeInfo { DataType = "nvarchar", MaxLength = 80 },
                Values = new() { null!, "分区'O", "" } },
            new PartitionScheme { SchemeName = "s]c", FunctionName = "f]n", Filegroups = new() { "p]g" } });
        Check(result.StartsWith("CREATE PARTITION FUNCTION [f]]n]", StringComparison.Ordinal)
            && result.Contains("NULL,N'分区''O',N''", StringComparison.Ordinal)
            && result.Contains("CREATE PARTITION SCHEME [s]]c]", StringComparison.Ordinal)
            && result.Contains("AS PARTITION [f]]n]", StringComparison.Ordinal)
            && result.Contains("TO ([p]]g])", StringComparison.Ordinal), "SQL Server partition DDL must preserve dependencies, boundaries and identifiers: " + result);
    }

    private static void VerifyPartitionBoundaryMapper()
    {
        var method = typeof(SqlServerInterpreter).GetMethod("FormatPartitionBoundary",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        string? Format(object value) => (string?)method.Invoke(null, new[] { value });
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            Check(Format(System.Data.SqlTypes.SqlDecimal.Parse("123456789012345678901234567890.12345678"))
                    == "123456789012345678901234567890.12345678",
                "SQL variant decimal(38,8) must preserve all digits beyond CLR decimal precision.");
            Check(Format(new System.Data.SqlTypes.SqlMoney(1234.5001m)) == "1234.5001"
                && Format(new System.Data.SqlTypes.SqlDouble(0.125)) == "0.125"
                && Format(new System.Data.SqlTypes.SqlSingle(0.125f)) == "0.125"
                && Format(new System.Data.SqlTypes.SqlString("O'Brien")) == "O'Brien"
                && Format(new System.Data.SqlTypes.SqlBinary(new byte[] { 0, 255 })) == "0x00FF"
                && Format(System.Data.SqlTypes.SqlDecimal.Null) is null && Format(DBNull.Value) is null,
                "Provider-specific boundary values must be lossless and culture-invariant.");
            Check(Format(new DateTime(2026, 1, 1).AddTicks(1)) == "2026-01-01T00:00:00.0000001"
                && Format(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(8)).AddTicks(1))
                    == "2026-01-01T00:00:00.0000001+08:00"
                && Format(TimeSpan.FromTicks(1)) == "00:00:00.0000001",
                "Date/time boundaries must preserve 100ns ticks and offsets.");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    private static async Task VerifySqliteIdentityAsync(DefaultTableDesignService service, SqliteConnection db, string file)
    {
        async Task Run(string sql)
        {
            await using var command = new SqliteCommand(sql, db);
            await command.ExecuteNonQueryAsync();
        }
        async Task<string?> Scalar(string sql)
        {
            await using var command = new SqliteCommand(sql, db);
            return Convert.ToString(await command.ExecuteScalarAsync());
        }

        await Run("""
            CREATE TABLE events(id INTEGER PRIMARY KEY AUTOINCREMENT, payload TEXT);
            INSERT INTO events(id,payload) VALUES(10,'a'),(99,'b');
            DELETE FROM events;
            CREATE TABLE sparse("rowid" TEXT, payload TEXT);
            INSERT INTO sparse(_rowid_,rowid,payload) VALUES(7,'s','z'),(88,'t','y');
            CREATE UNIQUE INDEX sparse_partial ON sparse(payload COLLATE NOCASE DESC) WHERE rowid='s';
            CREATE INDEX sparse_expr ON sparse(length(payload));
            """);
        var events = await service.LoadTableAsync("sqlite-rebuild", file, "events", null, false);
        events.Design.Columns.Single(c => c.Name == "payload").DefaultValue = "'new'";
        var preview = await service.GenerateScriptsAsync("sqlite-rebuild", file, events.Design);
        Check(preview.IsSuccess, "Empty autoincrement table rebuild preview: " + preview.ErrorMessage);
        // Historical high-water can advance after preview without any schema change.
        await Run("INSERT INTO events(id) VALUES(110); DELETE FROM events;");
        var applied = await service.SavePreviewAsync(preview);
        Check(applied.IsSuccess, "Empty autoincrement table rebuild: " + applied.ErrorMessage);
        await Run("INSERT INTO events DEFAULT VALUES");
        Check(await Scalar("SELECT id FROM events") == "111", "Rebuild must not reuse deleted AUTOINCREMENT IDs.");

        var sparse = await service.LoadTableAsync("sqlite-rebuild", file, "sparse", null, false);
        Check(sparse.IsSuccess, "Sparse rowid/partial index fixture: " + sparse.ErrorMessage);
        sparse.Design.Columns.Single(c => c.Name == "payload").DefaultValue = "'z'";
        var first = await service.GenerateScriptsAsync("sqlite-rebuild", file, sparse.Design);
        Check(first.IsSuccess, "Sparse table preview: " + first.ErrorMessage);
        await Run("CREATE TRIGGER sparse_writer AFTER INSERT ON sparse BEGIN SELECT 1; END;");
        Check(!(await service.SavePreviewAsync(first)).IsSuccess, "Schema drift after preview must not discard a new trigger.");
        sparse = await service.LoadTableAsync("sqlite-rebuild", file, "sparse", null, false);
        sparse.Design.Columns.Single(c => c.Name == "payload").DefaultValue = "'z'";
        sparse.Design.Name = "sparse_v2";
        var renamed = await service.GenerateScriptsAsync("sqlite-rebuild", file, sparse.Design);
        Check(renamed.IsSuccess, "Sparse table rename/rebuild preview: " + renamed.ErrorMessage);
        var result = await service.SavePreviewAsync(renamed);
        Check(result.IsSuccess, "Sparse table rename/rebuild failed: " + result.ErrorMessage);
        Check(await Scalar("SELECT group_concat(_rowid_) FROM (SELECT _rowid_ FROM sparse_v2 ORDER BY _rowid_)") == "7,88",
            "Rebuild should preserve gaps even when ROWID is shadowed by an ordinary column.");
        Check((await Scalar("SELECT sql FROM sqlite_master WHERE name='sparse_partial'"))?.Contains("WHERE rowid='s'") == true,
            "Rebuild and rename must retain partial index predicate.");
        Check(await Scalar("SELECT count(*) FROM sparse_v2 INDEXED BY sparse_expr WHERE length(payload)=1") == "2",
            "A noneditable expression-only index must survive rebuilding and renaming.");
        await Run("INSERT INTO sparse_v2(rowid,payload) VALUES('outside','Z')");
        bool rejected = false;
        try { await Run("INSERT INTO sparse_v2(rowid,payload) VALUES('s','Z')"); } catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { rejected = true; }
        Check(rejected, "Rebuilt partial index must preserve NOCASE UNIQUE semantics only within its predicate.");

        await Run("CREATE TABLE conflict_sample(code TEXT UNIQUE ON CONFLICT IGNORE, note TEXT)");
        var conflict = await service.LoadTableAsync("sqlite-rebuild", file, "conflict_sample", null, false);
        conflict.Design.Columns.Single(c => c.Name == "note").DefaultValue = "''";
        Check(!(await service.GenerateScriptsAsync("sqlite-rebuild", file, conflict.Design)).IsSuccess,
            "Rebuild must not silently replace an existing ON CONFLICT policy with ABORT.");
        await Run("CREATE TABLE generated_sample(v INTEGER, doubled INTEGER GENERATED ALWAYS AS (v * 2) STORED)");
        var generated = await service.LoadTableAsync("sqlite-rebuild", file, "generated_sample", null, false);
        Check(generated.IsSuccess, "Generated column fixture: " + generated.ErrorMessage);
        generated.Design.Columns.Single(c => c.Name == "v").DefaultValue = "1";
        var unsupported = await service.GenerateScriptsAsync("sqlite-rebuild", file, generated.Design);
        Check(!unsupported.IsSuccess && !unsupported.HasScripts, "Generated columns may not silently become ordinary columns.");
    }

    private static async Task VerifySqliteRebuildAsync()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(folder.FullName, "rebuild.db");
            using (File.Create(file)) { }
            var service = new DefaultTableDesignService(new QueryExecutionChecks.Connections(new ConnectionItem
            {
                Name = "sqlite-rebuild", DatabaseType = "Sqlite", Database = file,
            }));
            await using var db = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = file, Pooling = false,
            }.ToString());
            await db.OpenAsync();
            await using (var setup = new SqliteCommand("""
                PRAGMA foreign_keys = ON;
                CREATE TABLE parents(id INTEGER PRIMARY KEY);
                CREATE TABLE items(
                  id INTEGER PRIMARY KEY AUTOINCREMENT,
                  code TEXT NOT NULL,
                  label TEXT DEFAULT 'x',
                  amount NUMERIC(10,2) CHECK (amount >= 0),
                  parent_id INTEGER,
                  alias TEXT UNIQUE,
                  CONSTRAINT uq_code UNIQUE (label, code),
                  CONSTRAINT ck_code CHECK (length(code) > 0),
                  CONSTRAINT fk_parent FOREIGN KEY (parent_id) REFERENCES parents(id) ON DELETE SET NULL ON UPDATE RESTRICT
                );
                CREATE INDEX ix_items_label ON items(label);
                CREATE TRIGGER trg_items AFTER INSERT ON items BEGIN UPDATE items SET label = lower(label) WHERE id = NEW.id; END;
                CREATE TABLE children(id INTEGER PRIMARY KEY, item_id INTEGER REFERENCES items(id));
                INSERT INTO parents(id) VALUES (1);
                INSERT INTO items(id, code, label, amount, parent_id, alias) VALUES (1, 'A', 'Hello', 1.5, 1, 'a1');
                INSERT INTO children(id, item_id) VALUES (1, 1);
                """, db))
            {
                await setup.ExecuteNonQueryAsync();
            }

            var loaded = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            Check(loaded.IsSuccess, "SQLite rich fixture must load: " + loaded.ErrorMessage);
            var fkMetadata = loaded.Design.ForeignKeys.Single();
            Check(fkMetadata.UpdateAction == "RESTRICT" && fkMetadata.DeleteAction == "SET NULL",
                $"SQLite metadata must preserve exact FK actions, got {fkMetadata.UpdateAction}/{fkMetadata.DeleteAction}.");
            var codeColumn = loaded.Design.Columns.Single(c => c.Name == "code");
            Check(codeColumn.CanEditStructure && codeColumn.CanEditDefault
                  && !loaded.Design.Columns.Single(c => c.Name == "id").CanEditStructure,
                "SQLite ordinary columns must be editable while identity columns stay protected.");

            var design = loaded.Design;
            design.Columns.Single(c => c.Name == "label").DefaultValue = "'y'";
            design.Columns.Add(new TableDesignColumn { Name = "note", DataType = "TEXT", DefaultValue = "'n'" });
            design.Constraints.Add(new TableDesignConstraint { Name = "ck_label_len", Definition = "length(label) > 0" });
            design.ForeignKeys.Single().DeleteAction = "CASCADE";
            var preview = await service.GenerateScriptsAsync("sqlite-rebuild", file, design);
            Check(preview.IsSuccess && preview.HasScripts
                  && preview.Script.Contains("__dbm_rebuild_items", StringComparison.OrdinalIgnoreCase)
                  && preview.Script.Contains("CREATE TRIGGER", StringComparison.OrdinalIgnoreCase)
                  && preview.Script.Contains("ix_items_label", StringComparison.OrdinalIgnoreCase),
                "SQLite rebuild preview must recreate the table, indexes and triggers: " + preview.ErrorMessage + "\n" + preview.Script);
            var saved = await service.SavePreviewAsync(preview);
            Check(saved.IsSuccess && saved.ScriptCount > 5,
                "SQLite rebuild must execute successfully: " + saved.ErrorMessage);

            await using (var verify = new SqliteCommand("SELECT label, code, amount, parent_id, alias, note FROM items WHERE id=1", db))
            await using (var reader = await verify.ExecuteReaderAsync())
            {
                Check(await reader.ReadAsync(), "SQLite rebuild must retain row 1.");
                Check((string)reader.GetValue(0) == "hello" && (string)reader.GetValue(1) == "A"
                      && Convert.ToDecimal(reader.GetValue(2)) == 1.5m
                      && Convert.ToInt64(reader.GetValue(3)) == 1
                      && (string)reader.GetValue(4) == "a1"
                      && (string)reader.GetValue(5) == "n",
                    "SQLite rebuild must retain column values and fill new columns with defaults.");
            }

            await using (var child = new SqliteCommand("SELECT item_id FROM children WHERE id=1", db))
                Check(Convert.ToInt64(await child.ExecuteScalarAsync()) == 1,
                    "SQLite rebuild must preserve dependent child rows.");

            var reloaded = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            Check(reloaded.IsSuccess && reloaded.Design.Columns.Count == 7
                  && reloaded.Design.Constraints.Any(c => c.Name == "ck_label_len")
                  && reloaded.Design.ForeignKeys.Single().DeleteAction == "CASCADE"
                  && reloaded.Design.ForeignKeys.Single().UpdateAction == "RESTRICT",
                "Reloaded SQLite metadata must reflect rebuilt columns, constraints and FK actions: "
                + (reloaded.ErrorMessage ?? string.Empty));

            await using (var index = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_items_label' AND tbl_name='items'", db))
                Check(Convert.ToInt64(await index.ExecuteScalarAsync()) == 1,
                    "Named SQLite index must be recreated after rebuild.");

            await using (var triggerInsert = new SqliteCommand(
                "INSERT INTO items(id, code, label, alias) VALUES (2, 'B', 'MiXeD', 'b2')", db))
                await triggerInsert.ExecuteNonQueryAsync();
            await using (var triggerRow = new SqliteCommand("SELECT label FROM items WHERE id=2", db))
                Check((string?)await triggerRow.ExecuteScalarAsync() == "mixed",
                    "SQLite triggers must be recreated and remain active after rebuild.");

            bool duplicateAliasRejected = false;
            try
            {
                await using var duplicate = new SqliteCommand(
                    "INSERT INTO items(id, code, label, alias) VALUES (9, 'Z', 'z', 'a1')", db);
                await duplicate.ExecuteNonQueryAsync();
            }
            catch (SqliteException ex) when (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                duplicateAliasRejected = true;
            }
            Check(duplicateAliasRejected, "Unnamed inline UNIQUE constraint must survive SQLite rebuild.");

            bool duplicatePairRejected = false;
            try
            {
                await using var duplicate = new SqliteCommand(
                    "INSERT INTO items(id, code, label, alias) VALUES (10, 'A', 'hello', 'a2')", db);
                await duplicate.ExecuteNonQueryAsync();
            }
            catch (SqliteException ex) when (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                duplicatePairRejected = true;
            }
            Check(duplicatePairRejected, "Named UNIQUE constraint must survive SQLite rebuild.");

            bool checkRejected = false;
            try
            {
                await using var invalid = new SqliteCommand(
                    "INSERT INTO items(id, code, label, alias) VALUES (11, 'C', '', 'c1')", db);
                await invalid.ExecuteNonQueryAsync();
            }
            catch (SqliteException ex) when (ex.Message.Contains("CHECK", StringComparison.OrdinalIgnoreCase))
            {
                checkRejected = true;
            }
            Check(checkRejected, "Added CHECK constraint must be enforced after SQLite rebuild.");

            await using (var fkList = new SqliteCommand("SELECT \"table\" FROM pragma_foreign_key_list('children')", db))
            {
                var referenced = Convert.ToString(await fkList.ExecuteScalarAsync());
                Check(referenced == "items", $"Child FK must still reference items after rebuild: {referenced}");
            }

            bool invalidChildRejected = false;
            try
            {
                await using var invalidChild = new SqliteCommand("INSERT INTO children(id, item_id) VALUES (2, 999)", db);
                await invalidChild.ExecuteNonQueryAsync();
            }
            catch (SqliteException ex) when (ex.Message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
            {
                invalidChildRejected = true;
            }
            Check(invalidChildRejected, "Foreign keys must be enforced again after SQLite rebuild.");

            // 约束不满足现有数据时必须失败并完整回滚（含新表与触发器）。
            var failing = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            failing.Design.Columns.Single(c => c.Name == "label").DefaultValue = "'should-not-apply'";
            failing.Design.Constraints.Add(new TableDesignConstraint { Name = "ck_amount_high", Definition = "amount > 100" });
            var failingPreview = await service.GenerateScriptsAsync("sqlite-rebuild", file, failing.Design);
            Check(failingPreview.IsSuccess, "Rebuild script generation must succeed before execution: " + failingPreview.ErrorMessage);
            var failedSave = await service.SavePreviewAsync(failingPreview);
            Check(!failedSave.IsSuccess && failedSave.ErrorMessage.Contains("ck_amount_high", StringComparison.OrdinalIgnoreCase),
                "SQLite rebuild that violates existing rows must fail: " + failedSave.ErrorMessage);
            var afterRollback = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            Check(afterRollback.IsSuccess
                  && !afterRollback.Design.Constraints.Any(c => c.Name == "ck_amount_high")
                  && afterRollback.Design.Columns.Single(c => c.Name == "label").DefaultValue?.Contains("'y'") == true,
                "Failed SQLite rebuild must roll back to the previous definition.");
            await using (var leftover = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE '__dbm_rebuild_%'", db))
                Check(Convert.ToInt64(await leftover.ExecuteScalarAsync()) == 0,
                    "Failed SQLite rebuild must not leave temporary tables behind.");
            await using (var triggerAfterRollback = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='trg_items'", db))
                Check(Convert.ToInt64(await triggerAfterRollback.ExecuteScalarAsync()) == 1,
                    "Failed SQLite rebuild rollback must restore the trigger.");

            // 外键检查：新增 FK 与现有数据不匹配时必须在提交前发现并回滚。
            var badForeignKey = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            badForeignKey.Design.ForeignKeys.Add(new TableDesignForeignKey
            {
                Name = "fk_bad_label",
                ReferencedTableName = "parents",
                DeleteAction = "NO ACTION",
                UpdateAction = "NO ACTION",
                Columns = new List<ForeignKeyMapping> { new() { ColumnName = "label", ReferencedColumnName = "id" } },
            });
            var badPreview = await service.GenerateScriptsAsync("sqlite-rebuild", file, badForeignKey.Design);
            Check(badPreview.IsSuccess, "Bad FK preview should generate: " + badPreview.ErrorMessage);
            var badSave = await service.SavePreviewAsync(badPreview);
            Check(!badSave.IsSuccess && badSave.ErrorMessage.Contains("外键检查未通过", StringComparison.Ordinal),
                "SQLite rebuild must detect Foreign Key violations before commit: " + badSave.ErrorMessage);
            var afterFkFailure = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            Check(afterFkFailure.IsSuccess && afterFkFailure.Design.ForeignKeys.All(f => f.Name != "fk_bad_label"),
                "Foreign Key check failure must roll back the rebuilt table.");

            // 主键与列类型变更走同一重建路径。
            await using (var plainSetup = new SqliteCommand(
                "CREATE TABLE plain(id INTEGER NOT NULL, score TEXT, tag TEXT COLLATE NOCASE) STRICT; " +
                "INSERT INTO plain(id, score, tag) VALUES (1, '10', 'Alpha'), (2, '20', 'Beta');", db))
                await plainSetup.ExecuteNonQueryAsync();
            var plain = await service.LoadTableAsync("sqlite-rebuild", file, "plain", null, false);
            Check(plain.IsSuccess && plain.Design.PrimaryKey is null, "Plain table must load without primary key.");
            plain.Design.PrimaryKey = new TableDesignKey { Name = "PK_plain", Columns = new() { "id" } };
            plain.Design.Columns.Single(c => c.Name == "score").DataType = "INTEGER";
            var plainPreview = await service.GenerateScriptsAsync("sqlite-rebuild", file, plain.Design);
            Check(plainPreview.IsSuccess && plainPreview.Script.Contains("PRIMARY KEY", StringComparison.OrdinalIgnoreCase),
                "SQLite primary key addition must generate rebuild DDL: " + plainPreview.ErrorMessage);
            var plainSaved = await service.SavePreviewAsync(plainPreview);
            Check(plainSaved.IsSuccess, "SQLite primary key and type rebuild must save: " + plainSaved.ErrorMessage);
            var plainReloaded = await service.LoadTableAsync("sqlite-rebuild", file, "plain", null, false);
            Check(plainReloaded.IsSuccess
                  && plainReloaded.Design.PrimaryKey?.Columns.SequenceEqual(new[] { "id" }) == true
                  && plainReloaded.Design.Columns.Single(c => c.Name == "score").DataType.Equals("INTEGER", StringComparison.OrdinalIgnoreCase),
                "Reloaded plain table must show the new primary key and column type: " + plainReloaded.ErrorMessage);
            await using (var converted = new SqliteCommand("SELECT typeof(score) || ':' || score FROM plain WHERE id=1", db))
                Check((string?)await converted.ExecuteScalarAsync() == "integer:10",
                    "Rebuild data copy must apply the new column affinity.");
            await using (var plainSql = new SqliteCommand("SELECT sql FROM sqlite_master WHERE type='table' AND name='plain'", db))
            {
                string recreatedSql = (string?)await plainSql.ExecuteScalarAsync() ?? string.Empty;
                Check(recreatedSql.Contains("STRICT", StringComparison.OrdinalIgnoreCase)
                      && recreatedSql.Contains("COLLATE NOCASE", StringComparison.OrdinalIgnoreCase),
                    "SQLite rebuild must preserve table options and column collation: " + recreatedSql);
            }
            await using (var collated = new SqliteCommand("SELECT COUNT(*) FROM plain WHERE tag = 'alpha'", db))
                Check(Convert.ToInt64(await collated.ExecuteScalarAsync()) == 1,
                    "Column collation must remain effective after SQLite rebuild.");

            // 表重命名与重建同批执行：触发器定义需指向新表名。
            var rename = await service.LoadTableAsync("sqlite-rebuild", file, "items", null, false);
            rename.Design.Name = "items_v2";
            rename.Design.Columns.Single(c => c.Name == "label").DefaultValue = "'w'";
            var renamePreview = await service.GenerateScriptsAsync("sqlite-rebuild", file, rename.Design);
            Check(renamePreview.IsSuccess
                  && renamePreview.Script.Contains("RENAME TO", StringComparison.OrdinalIgnoreCase)
                  && renamePreview.Script.Contains("__dbm_rebuild_items_v2", StringComparison.OrdinalIgnoreCase),
                "Rename plus rebuild must be generated as one plan: " + renamePreview.ErrorMessage + "\n" + renamePreview.Script);
            var renameSaved = await service.SavePreviewAsync(renamePreview);
            Check(renameSaved.IsSuccess, "Rename plus rebuild must save: " + renameSaved.ErrorMessage);
            await using (var renamedTrigger = new SqliteCommand(
                "INSERT INTO items_v2(id, code, label, alias) VALUES (3, 'C', 'UPPER', 'c3')", db))
                await renamedTrigger.ExecuteNonQueryAsync();
            await using (var renamedTriggerRow = new SqliteCommand("SELECT label FROM items_v2 WHERE id=3", db))
                Check((string?)await renamedTriggerRow.ExecuteScalarAsync() == "upper",
                    "Trigger must be retargeted to the renamed table after rebuild.");
            await using (var renamedData = new SqliteCommand("SELECT COUNT(*) FROM items_v2 WHERE id=1 AND note='n'", db))
                Check(Convert.ToInt64(await renamedData.ExecuteScalarAsync()) == 1,
                    "Rename plus rebuild must preserve existing rows.");

            await VerifySqliteIdentityAsync(service, db, file);

            // 分区页等显式脚本执行路径共用 ExecuteScriptAsync：事务内执行，失败回滚。
            var scriptResult = await service.ExecuteScriptAsync("sqlite-rebuild", file,
                "ALTER TABLE items_v2 ADD COLUMN extra TEXT; UPDATE items_v2 SET extra = 'ok' WHERE id = 1;");
            Check(scriptResult.IsSuccess && scriptResult.ScriptCount == 2,
                "ExecuteScriptAsync must run explicit DDL/DML script: " + scriptResult.ErrorMessage);
            await using (var explicitValue = new SqliteCommand("SELECT extra FROM items_v2 WHERE id=1", db))
                Check((string?)await explicitValue.ExecuteScalarAsync() == "ok",
                    "Explicit script statements must be applied in order.");
            var failingScript = await service.ExecuteScriptAsync("sqlite-rebuild", file,
                "UPDATE items_v2 SET extra = 'changed' WHERE id = 1; ALTER TABLE missing_table ADD COLUMN x TEXT;");
            Check(!failingScript.IsSuccess && !string.IsNullOrEmpty(failingScript.ErrorMessage),
                "ExecuteScriptAsync must report errors from failing statements.");
            await using (var rolledBackValue = new SqliteCommand("SELECT extra FROM items_v2 WHERE id=1", db))
                Check((string?)await rolledBackValue.ExecuteScalarAsync() == "ok",
                    "ExecuteScriptAsync must roll back all statements when one statement fails.");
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

using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using Microsoft.Data.Sqlite;
using Npgsql;

internal static class ConvertObjectSelectionChecks
{
    private static readonly DefaultConvertService Service = new();

    public static async Task RunAsync()
    {
        var statements = new SchemaInfo();
        statements.Views.Add(new View
        {
            Name = "existing", Definition = "-- header\nCREATE /* gap */ OR\n REPLACE VIEW existing AS SELECT 'CREATE OR REPLACE' AS value;"
        });
        statements.Procedures.Add(new Procedure { Name = "p", Definition = "ALTER PROCEDURE p AS SELECT 1;" });
        statements.TableTriggers.Add(new TableTrigger { Name = "tr", Definition = "CREATE OR ALTER TRIGGER tr ON t AFTER INSERT AS SELECT 1;" });
        DbConverter.MakeMigrationScriptsCreateOnly(statements);
        Check(statements.Views.Single().Definition.Contains("'CREATE OR REPLACE'") &&
            statements.Views.Single().Definition.IndexOf("REPLACE", StringComparison.Ordinal) ==
            statements.Views.Single().Definition.LastIndexOf("REPLACE", StringComparison.Ordinal) &&
            statements.Procedures.Single().Definition.StartsWith("CREATE PROCEDURE", StringComparison.Ordinal) &&
            !statements.TableTriggers.Single().Definition.Contains("ALTER"),
            "只改对象的创建语句头，不应改写正文。");
        var folder = Directory.CreateTempSubdirectory("dbm-scope-");
        try
        {
            var source = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "source.db") };
            var target = new ConnectionItem { DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "target.db") };
            await Sqlite(source, """
                CREATE TABLE keep_tbl (id integer PRIMARY KEY, flag integer NOT NULL DEFAULT 0);
                CREATE TABLE skip_tbl (id integer PRIMARY KEY);
                CREATE VIEW keep_v AS SELECT id FROM keep_tbl;
                CREATE VIEW skip_v AS SELECT id FROM skip_tbl;
                CREATE TRIGGER keep_tr AFTER INSERT ON keep_tbl BEGIN UPDATE keep_tbl SET flag=1 WHERE id=NEW.id; END;
                CREATE TRIGGER skip_tr AFTER INSERT ON keep_tbl BEGIN UPDATE keep_tbl SET flag=9 WHERE id=NEW.id; END;
                INSERT INTO keep_tbl VALUES (1,0);
                INSERT INTO skip_tbl VALUES (3);
                """);
            await Sqlite(target, "PRAGMA user_version = 2;");
            var catalog = await Service.LoadSourceObjectsAsync(source);
            Check(catalog.Count == 6 && catalog.Count(o => o.Kind == DatabaseObjectType.Trigger && o.Parent == "keep_tbl") == 2,
                "目录应列出表、视图、触发器及所属表：" + string.Join(", ", catalog.Select(o => o.DisplayName)));

            ConvertOptions Specific(params string[] names) => new()
            {
                ObjectSelection = new(ConvertObjectSelection.Supported, catalog.Where(o => names.Contains(o.Name)).ToHashSet()),
                UseTransaction = true,
                VerifyMode = ConvertVerifyMode.Checksum
            };

            var vm = new ConvertViewModel(new ProfileDbConnectionService(null!), Service, new DefaultTaskCenterService())
            {
                SourceConnection = source,
                TargetConnection = target
            };
            Check(!vm.HasPreview && vm.PreviewMessage.Contains("尚未生成"), "预览页初次打开应提示如何生成。");
            await vm.LoadSourceObjectsCommand.ExecuteAsync(null);
            vm.ObjectSearch = "skip_";
            Check(vm.ObjectScopeSummary.Contains("搜索隐藏 3 个"), "搜索隐藏的已勾选源对象必须明确告知用户。");
            vm.ClearVisibleObjectsCommand.Execute(null);
            vm.ObjectSearch = "";
            Check(vm.VisibleSourceObjects.Count == 6 && vm.VisibleSourceObjects.Count(o => o.IsSelected) == 3,
                "搜索后的全选/取消不能影响不可见对象。");
            vm.ObjectKinds.Single(o => o.Kind == DatabaseObjectType.Trigger).IsSelected = false;
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview && vm.PreviewTables is [{ Name: "keep_tbl" }] && vm.PreviewSql.Contains("keep_tbl")
                && vm.PreviewSql.Contains("keep_v") && !vm.PreviewSql.Contains("skip_tbl"),
                "界面表结构和目标 SQL 都要应用类型和逐项选择。");
            vm.VisibleSourceObjects.Single(o => o.Key?.Name == "keep_tbl").IsSelected = false;
            Check(!vm.HasPreview && vm.PreviewSql.Length == 0, "改变勾选必须清空旧预览与 SQL。");
            vm.SelectedMode = vm.Modes.Single(mode => mode.Value == ConvertMode.Data);
            Check(vm.VisibleObjectKinds is [{ Kind: DatabaseObjectType.Table }] && !vm.CanPreviewSchema,
                "仅数据模式应只显示表并禁用结构预览。");
            Check(vm.PreviewMessage.Contains("仅数据模式"), "仅数据模式可查看预览页说明，但不可生成结构预览。");
            vm.SelectedMode = vm.Modes.Single(mode => mode.Value == ConvertMode.Schema);
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview && vm.PreviewTables.Count == 0 && vm.PreviewSql.Contains("keep_v"),
                "只选视图时没有表格，仍应展示目标 SQL。");
            Check(Equals(0L, await Sqlite(target, "SELECT COUNT(*) FROM sqlite_master WHERE type IN ('table','view','trigger')")),
                "预览不得创建任何对象。");
            Check(!vm.CanUseBulkCopy && !vm.CanVerifyAfterConvert,
                "仅结构模式不应启用数据批量和内容校验选项。");
            vm.UseTransaction = true;
            Check(!vm.CanContinueOnObjectError, "使用事务时不应启用自动继续。");
            vm.ObjectSearch = "keep_";
            vm.ClearAllObjectsCommand.Execute(null);
            vm.ObjectSearch = "";
            Check(vm.VisibleSourceObjects.All(o => !o.IsSelected) && vm.ObjectScopeSummary.Contains("已勾选 0") && !vm.HasPreview,
                "全部清空应同时清理搜索之外的勾选和旧预览。");

            var chosen = Specific("keep_tbl", "keep_v");
            var forcedPreviewSource = new SqliteInterpreter(new ConnectionInfo { Database = source.Database }, new DbInterpreterOption());
            var forcedPreviewTarget = new SqliteInterpreter(new ConnectionInfo { Database = target.Database }, new DbInterpreterOption());
            var forcedSchema = await forcedPreviewSource.GetSchemaInfoAsync(new SchemaInfoFilter
            {
                DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column | DatabaseObjectType.PrimaryKey,
                TableNames = new[] { "keep_tbl" },
            });
            using (var forcedPreview = new DbConverter(
                new DbConveterInfo { DbInterpreter = forcedPreviewSource },
                new DbConveterInfo { DbInterpreter = forcedPreviewTarget }))
            {
                forcedPreview.Option.GenerateScriptMode = GenerateScriptMode.Schema | GenerateScriptMode.Data;
                forcedPreview.Option.NeedPreview = true;
                forcedPreview.Option.ExecuteScriptOnTargetServer = true;
                forcedPreview.Option.CreateSchemaIfNotExists = true;
                var forcedResult = await forcedPreview.Convert(CancellationToken.None, forcedSchema);
                Check(forcedResult.InfoType != DbConvertResultInfoType.Error,
                    $"Forced preview should translate without target execution: {forcedResult.Message}");
                Check(Equals(0L, await Sqlite(target, "SELECT COUNT(*) FROM sqlite_master WHERE name='keep_tbl'")),
                    "NeedPreview must override ExecuteScriptOnTargetServer even for direct DbConverter callers.");
            }

            var confirmTarget = new ConnectionItem
            {
                DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "confirm_target.db")
            };
            await Sqlite(confirmTarget, "PRAGMA user_version=1;");
            var confirmationTasks = new DefaultTaskCenterService();
            var confirmationVm = new ConvertViewModel(new ProfileDbConnectionService(null!), Service, confirmationTasks)
            {
                SourceConnection = source, TargetConnection = confirmTarget,
                NeedPreview = true, SelectedMode = vm.Modes.Single(mode => mode.Value == ConvertMode.Schema),
            };
            await confirmationVm.LoadSourceObjectsCommand.ExecuteAsync(null);
            confirmationVm.ClearAllObjectsCommand.Execute(null);
            confirmationVm.VisibleSourceObjects.Single(o => o.Key?.Name == "keep_tbl").IsSelected = true;
            await confirmationVm.ExecuteCommand.ExecuteAsync(null);
            Check(confirmationVm.HasPreview && confirmationTasks.Runs.Count == 0
                && Equals(0L, await Sqlite(confirmTarget, "SELECT COUNT(*) FROM sqlite_master WHERE name='keep_tbl'")),
                "首次执行只能生成并停留在预览，不得登记转换或写目标。");
            var confirmed = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            confirmationTasks.TaskFinished += run => confirmed.TrySetResult(run);
            await confirmationVm.ExecuteCommand.ExecuteAsync(null);
            var confirmationRun = await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(confirmationRun.State == TaskRunState.Completed
                && Equals(1L, await Sqlite(confirmTarget, "SELECT COUNT(*) FROM sqlite_master WHERE name='keep_tbl'")),
                "预览后的第二次明确执行才应真正转换。");

            var preview = await Service.PreviewAsync(source, target, chosen);
            var schema = preview.TranslatedSchemaInfo;
            Check(preview.IsSuccess && schema is { Tables: [{ Name: "keep_tbl" }], Views: [{ Name: "keep_v" }], TableTriggers: [] }
                && schema.TableColumns.Count == 2 && schema.TablePrimaryKeys.Count == 1,
                "预览选择白名单，仍保留表列和主键：" + preview.Message);

            var unrelated = await Service.PreviewAsync(source, target, Specific("skip_tbl"));
            var stalePreview = await Service.ConvertAsync(source, target, ConvertMode.Schema, chosen,
                targetSchemaInfo: unrelated.TranslatedSchemaInfo);
            Check(stalePreview.ResultType == ConvertResultType.Error && stalePreview.Message.Contains("preview"),
                "以前选择范围的预览不可覆盖本次白名单。");

            var run = await Service.ConvertAsync(source, target, ConvertMode.SchemaAndData, chosen, targetSchemaInfo: schema);
            Check(run.ResultType == ConvertResultType.Information && run.TableVerifications is [{ IsVerified: true }],
                "执行预览白名单并校验仅迁移一张表：" + run.Message);
            Check(Equals(2L, await Sqlite(target,
                "SELECT count(*) FROM sqlite_master WHERE name IN ('keep_tbl','keep_v','skip_tbl','skip_v','keep_tr','skip_tr')")),
                "未选表、视图或触发器被写入目标库。");

            var canceledTarget = new ConnectionItem
            {
                DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, "cancel_verify.db")
            };
            await Sqlite(canceledTarget, "PRAGMA user_version = 1");
            using var verifyCancel = new CancellationTokenSource();
            var canceledVerification = await Service.ConvertAsync(source, canceledTarget, ConvertMode.SchemaAndData,
                Specific("keep_tbl"), message =>
                {
                    if (message.StartsWith("正在校验转换结果", StringComparison.Ordinal))
                        verifyCancel.Cancel();
                }, cancellationToken: verifyCancel.Token);
            Check(canceledVerification.IsCanceled && canceledVerification.Message.Contains("目标端执行阶段已完成") &&
                Equals(1L, await Sqlite(canceledTarget, "SELECT COUNT(*) FROM keep_tbl")),
                "取消后置校验不能被描述成数据已回滚：" + canceledVerification.Message);

            // Use multiple copy batches so the second one can fail after the first one was written.
            await Sqlite(source, """
                CREATE TABLE copy_outcome (id integer PRIMARY KEY);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<501)
                INSERT INTO copy_outcome SELECT i FROM n;
                """);
            var outcomeKey = (await Service.LoadSourceObjectsAsync(source)).Single(k => k.Name == "copy_outcome");
            foreach (bool transaction in new[] { true, false })
            {
                var outcomeTarget = new ConnectionItem
                {
                    DatabaseType = "Sqlite", Database = Path.Combine(folder.FullName, $"outcome_{transaction}.db")
                };
                await Sqlite(outcomeTarget, "CREATE TABLE copy_outcome(id integer PRIMARY KEY); INSERT INTO copy_outcome VALUES (501);");
                var failedCopy = await Service.ConvertAsync(source, outcomeTarget, ConvertMode.Data, new ConvertOptions
                {
                    UseTransaction = transaction,
                    BulkCopy = true,
                    ObjectSelection = new(DatabaseObjectType.Table, new HashSet<ConvertObjectKey> { outcomeKey })
                });
                var count = await Sqlite(outcomeTarget, "SELECT count(*) FROM copy_outcome");
                Check(failedCopy.ResultType == ConvertResultType.Error &&
                    (transaction
                        ? failedCopy.Message.Contains("事务已确认回滚") && Equals(1L, count)
                        : failedCopy.Message.Contains("可能已留下部分变更") && Equals(501L, count)),
                    $"批次失败应区分已回滚和部分写入，实际行数 {count}：{failedCopy.Message}");
            }

            var triggerOnly = await Service.ConvertAsync(source, target, ConvertMode.Schema, Specific("keep_tr"));
            Check(triggerOnly.ResultType == ConvertResultType.Information, "应能给目标已有表单独迁移触发器：" + triggerOnly.Message);
            Check(Equals("keep_tr", await Sqlite(target, "SELECT group_concat(name) FROM sqlite_master WHERE type='trigger'")),
                "只允许创建选中的触发器。");
            await Sqlite(target, "INSERT INTO keep_tbl(id) VALUES (2);");
            Check(Equals(1L, await Sqlite(target, "SELECT flag FROM keep_tbl WHERE id=2;")), "选中的触发器应实际运行。");

            var dataOnly = await Service.ConvertAsync(source, target, ConvertMode.Data, Specific("keep_v"));
            Check(dataOnly.ResultType == ConvertResultType.Error && dataOnly.Message.Contains("至少需要勾选一张表"),
                "仅数据模式不能把视图视为表，也不能回退到全库。");
            var empty = await Service.PreviewAsync(source, target, Specific());
            Check(!empty.IsSuccess, "空白名单不能回退到全库预览。");
            var stale = Specific("skip_tbl");
            await Sqlite(source, "DROP TABLE skip_tbl;");
            var staleRun = await Service.ConvertAsync(source, target, ConvertMode.Schema, stale);
            Check(staleRun.ResultType == ConvertResultType.Error && staleRun.Message.Contains("skip_tbl"),
                "过期选择应该提示刷新，而非扩大迁移范围。");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            folder.Delete(true);
        }

        if (Environment.GetEnvironmentVariable("DBM_OBJECT_SCOPE_POSTGRES") is { Length: > 0 } pg)
            await RunPostgresAsync(pg);
        Console.WriteLine("Conversion object selection checks passed: exact preview/execute, trigger-only, data-only, and stale/empty selections.");
    }

    private static async Task RunPostgresAsync(string connectionString)
    {
        var config = new NpgsqlConnectionStringBuilder(connectionString);
        await using var db = new NpgsqlConnection(config.ConnectionString);
        await db.OpenAsync();
        static async Task<object?> Sql(NpgsqlConnection conn, string text)
        {
            await using var command = new NpgsqlCommand(text, conn);
            return await command.ExecuteScalarAsync();
        }
        ConnectionItem Endpoint(string database) => new()
        {
            DatabaseType = "Postgres", Server = config.Host!, Port = config.Port.ToString(),
            Database = database, UserId = config.Username, Password = config.Password
        };

        string prefix = "obj_scope_" + Guid.NewGuid().ToString("N")[..10];
        string a = prefix + "_a", b = prefix + "_b", dest = a, unused = prefix + "_unused";
        string targetDatabase = prefix + "_db";
        await Sql(db, $"CREATE DATABASE {targetDatabase};");
        try
        {
            await Sql(db, $"""
                CREATE SCHEMA {a}; CREATE SCHEMA {b};
                CREATE TABLE {a}.same_name(id int); CREATE TABLE {b}.same_name(id int);
                CREATE PROCEDURE {a}.same_name(x integer) LANGUAGE plpgsql AS $$BEGIN NULL; END;$$;
                CREATE PROCEDURE {a}.same_name(x text) LANGUAGE plpgsql AS $$BEGIN NULL; END;$$;
                CREATE PROCEDURE {b}.same_name(x text) LANGUAGE plpgsql AS $$BEGIN NULL; END;$$;
                """);
            var source = Endpoint(config.Database!);
            var target = Endpoint(targetDatabase);
            var keys = (await Service.LoadSourceObjectsAsync(source))
                .Where(key => key.Name == "same_name" && (key.Schema == a || key.Schema == b)).ToArray();
            Check(keys.Length == 5, "目录应独立显示跨 Schema 同名对象和两个重载。");
            var chosen = keys.Single(o => o.Schema == a && o.Kind == DatabaseObjectType.Procedure && o.Signature == "integer");
            var options = new ConvertOptions
            {
                CreateSchemaIfNotExists = true,
                UseTransaction = true,
                ObjectSelection = new(DatabaseObjectType.Procedure, new HashSet<ConvertObjectKey> { chosen }),
                SchemaMappings = [new() { SourceSchema = a, TargetSchema = dest }, new() { SourceSchema = b, TargetSchema = unused }]
            };
            var preview = await Service.PreviewAsync(source, target, options);
            Check(preview.IsSuccess && preview.TranslatedSchemaInfo?.Procedures is [{ IdentitySignature: "integer" }] &&
                preview.TranslatedSchemaInfo.Tables.Count == 0 && preview.TargetSql.Contains("same_name")
                && preview.TargetSql.Contains("CREATE", StringComparison.OrdinalIgnoreCase),
                "仅迁移存储过程时也应生成可查看的 SQL：" + preview.Message);
            var run = await Service.ConvertAsync(source, target, ConvertMode.Schema, options, targetSchemaInfo: preview.TranslatedSchemaInfo);
            Check(run.ResultType == ConvertResultType.Information, "PG 单个存储过程执行失败：" + run.Message + string.Join("\n", run.Logs));
            await using var dst = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(config.ConnectionString) { Database = targetDatabase }.ConnectionString);
            await dst.OpenAsync();
            Check(Equals(1L, await Sql(dst, $"SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='{dest}' AND p.prokind='p'")),
                "目标应仅有选定重载。");
            Check(Equals(0L, await Sql(dst, $"SELECT count(*) FROM pg_namespace WHERE nspname='{unused}'")), "不能附带创建其他目标 Schema。");
            await Sql(db, $"""
                CREATE TABLE {a}."Notes"(id int PRIMARY KEY);
                INSERT INTO {a}."Notes" VALUES (42);
                CREATE TABLE {a}.another(id int);
                CREATE TABLE {a}.data_only(id int);
                INSERT INTO {a}.data_only VALUES (8);
                """);
            await Sql(dst, $"""
                CREATE TABLE {a}.notes(id int);
                CREATE SCHEMA {b};
                CREATE TABLE {b}."Notes"(id int);
                """);

            var tables = (await Service.LoadSourceObjectsAsync(source))
                .Where(key => key.Kind == DatabaseObjectType.Table && key.Schema == a).ToArray();

            ConvertOptions Tables(params string[] names) => new()
            {
                UseTransaction = true,
                ObjectSelection = new(DatabaseObjectType.Table, tables.Where(key => names.Contains(key.Name)).ToHashSet())
            };

            var emptySchema = Tables("Notes");
            emptySchema.CreateSchemaIfNotExists = true;
            emptySchema.SchemaMappings.Add(new() { SourceSchema = a, TargetSchema = unused });
            var emptyRun = await Service.ConvertAsync(source, target, ConvertMode.SchemaAndData, emptySchema);
            Check(emptyRun.ResultType == ConvertResultType.Information &&
                Equals(42, await Sql(dst, $"""SELECT id FROM {unused}."Notes" """)),
                "空目标 Schema 应正常创建并复制数据：" + emptyRun.Message);

            // Target schema exists but is empty of the exact identifier; neither
            // another schema nor a case variant should cause an "already exists".
            var copied = await Service.ConvertAsync(source, target, ConvertMode.SchemaAndData, Tables("Notes"));
            Check(copied.ResultType == ConvertResultType.Information &&
                Equals(42, await Sql(dst, $"""SELECT id FROM {a}."Notes" """)),
                "仅大小写或 Schema 不同不应报冲突；须实际建表且复制数据：" + copied.Message);

            var duplicate = await Service.ConvertAsync(source, target, ConvertMode.Schema, Tables("Notes", "another"));
            Check(duplicate.ResultType == ConvertResultType.Error && duplicate.Message.Contains(targetDatabase)
                && duplicate.Message.Contains($"{a}.Notes") && duplicate.Message.Contains("No changes were made")
                && Equals(0L, await Sql(dst, $"SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='{a}' AND c.relname='another'")),
                "真同名应报告实际库名和限定对象，且其它表也不得写入：" + duplicate.Message);

            await Sql(dst, $"""CREATE VIEW {a}.another AS SELECT 7 AS id""");
            var viewConflict = await Service.ConvertAsync(source, target, ConvertMode.Schema, Tables("another"));
            Check(viewConflict.ResultType == ConvertResultType.Error && viewConflict.Message.Contains("a view")
                && Equals(7, await Sql(dst, $"SELECT id FROM {a}.another")),
                "同名视图应明确报告对象类别，且不得覆盖：" + viewConflict.Message);


            // Existing and late-arriving objects must never be replaced implicitly.
            await Sql(db, $"""
                CREATE VIEW {a}.source_view AS SELECT 22 AS value;
                CREATE VIEW {a}.late_view AS SELECT 33 AS value;
                CREATE FUNCTION {a}.keep_fn() RETURNS integer LANGUAGE SQL AS $$SELECT 44$$;
                """);
            await Sql(dst, $"""
                CREATE VIEW {a}.source_view AS SELECT 11 AS value;
                CREATE FUNCTION {a}.keep_fn() RETURNS integer LANGUAGE SQL AS $$SELECT 55$$;
                """);
            var scriptKeys = await Service.LoadSourceObjectsAsync(source);
            ConvertOptions ScriptObject(DatabaseObjectType type, string name) => new()
            {
                UseTransaction = true,
                ObjectSelection = new(type, scriptKeys.Where(k => k.Kind == type && k.Schema == a && k.Name == name).ToHashSet())
            };

            var viewOptions = ScriptObject(DatabaseObjectType.View, "source_view");
            var viewPreview = await Service.PreviewAsync(source, target, viewOptions);
            Check(viewPreview.IsSuccess && viewPreview.ResultType == ConvertResultType.Warning &&
                viewPreview.TargetPreflightSummary.Contains("1 个重名") && viewPreview.Logs.Any(line => line.Contains($"\"{a}\".\"source_view\"")) &&
                !viewPreview.TargetSql.Contains("OR REPLACE", StringComparison.OrdinalIgnoreCase) &&
                Equals(11, await Sql(dst, $"SELECT value FROM {a}.source_view")),
                "只读预览应提示目标已存在的视图、展示不覆盖的 SQL 并保留旧定义：" + viewPreview.Message);
            var viewRun = await Service.ConvertAsync(source, target, ConvertMode.Schema, viewOptions,
                targetSchemaInfo: viewPreview.TranslatedSchemaInfo);
            Check(viewRun.ResultType == ConvertResultType.Error && viewRun.Message.Contains($"{a}.source_view") &&
                Equals(11, await Sql(dst, $"SELECT value FROM {a}.source_view")),
                "迁移同名视图必须报冲突并保留原定义：" + viewRun.Message);

            var functionRun = await Service.ConvertAsync(source, target, ConvertMode.Schema,
                ScriptObject(DatabaseObjectType.Function, "keep_fn"));
            Check(functionRun.ResultType == ConvertResultType.Error &&
                Equals(55, await Sql(dst, $"SELECT {a}.keep_fn()")),
                "同名同签名函数必须保持原定义：" + functionRun.Message);

            bool lateCreated = false;
            var lateRun = await Service.ConvertAsync(source, target, ConvertMode.Schema,
                ScriptObject(DatabaseObjectType.View, "late_view"), onFeedback: message =>
                {
                    if (lateCreated || !message.Contains("Begin to sync schema", StringComparison.Ordinal)) return;
                    using var command = new NpgsqlCommand($"CREATE VIEW {a}.late_view AS SELECT 66 AS value", dst);
                    command.ExecuteNonQuery();
                    lateCreated = true;
                });
            Check(lateCreated && lateRun.ResultType == ConvertResultType.Error &&
                Equals(66, await Sql(dst, $"SELECT value FROM {a}.late_view")),
                "目标预检后新建的视图也不能被覆盖：" + lateRun.Message);

            await Sql(db, $"""
                CREATE TABLE {a}.needed_parent(id int PRIMARY KEY);
                CREATE TABLE {a}.dependent_child(pid int REFERENCES {a}.needed_parent);
                CREATE VIEW {a}.z_view_base AS SELECT id FROM {a}.needed_parent;
                CREATE VIEW {a}.a_view_top AS SELECT id FROM {a}.z_view_base;
                CREATE TABLE {a}.untouched_after_preflight(id int);
                """);
            var dependencyKeys = await Service.LoadSourceObjectsAsync(source);
            ConvertOptions ForDependencies(params string[] names) => new()
            {
                UseTransaction = false,
                ObjectSelection = new(DatabaseObjectType.Table | DatabaseObjectType.View,
                    dependencyKeys.Where(k => k.Schema == a && names.Contains(k.Name)).ToHashSet())
            };

            var missingDependencies = ForDependencies("a_view_top", "dependent_child", "untouched_after_preflight");
            var dependencyPreview = await Service.PreviewAsync(source, target, missingDependencies);
            Check(dependencyPreview.IsSuccess && dependencyPreview.ResultType == ConvertResultType.Warning &&
                dependencyPreview.TargetPreflightSummary.Contains("2 项依赖") &&
                dependencyPreview.Logs.Any(line => line.Contains("z_view_base")) &&
                dependencyPreview.Logs.Any(line => line.Contains("needed_parent")),
                "预览需提示所选视图及外键的缺失依赖：" + dependencyPreview.Message);

            var blocked = await Service.ConvertAsync(source, target, ConvertMode.Schema, missingDependencies);
            Check(blocked.ResultType == ConvertResultType.Error && blocked.Message.Contains("requires") &&
                blocked.Message.Contains("未向目标库发送写入命令") &&
                await Sql(dst, $"SELECT to_regclass('{a}.untouched_after_preflight')::text") is DBNull,
                "缺依赖应在第一个目标写入前停止，即使没开事务：" + blocked.Message);

            var orderedDependencies = ForDependencies("a_view_top", "z_view_base", "needed_parent");
            var orderedPreview = await Service.PreviewAsync(source, target, orderedDependencies);
            Check(orderedPreview.IsSuccess && orderedPreview.TargetPreflightSummary.Length == 0 &&
                orderedPreview.TargetSql.IndexOf("z_view_base", StringComparison.Ordinal) <
                orderedPreview.TargetSql.IndexOf("a_view_top", StringComparison.Ordinal),
                "所选视图应按依赖顺序生成预览。");
            var orderedRun = await Service.ConvertAsync(source, target, ConvertMode.Schema, orderedDependencies,
                targetSchemaInfo: orderedPreview.TranslatedSchemaInfo);
            Check(orderedRun.ResultType == ConvertResultType.Information &&
                Equals(0L, await Sql(dst, $"SELECT count(*) FROM {a}.a_view_top")),
                "依赖顺序执行后视图可正常查询：" + orderedRun.Message);
            var external = await Service.ConvertAsync(source, target, ConvertMode.Schema, ForDependencies("dependent_child"));
            Check(external.ResultType == ConvertResultType.Information,
                "目标已备好的外部父表可满足外键依赖：" + external.Message);

            // Existence is not column compatibility. A late DDL error must not
            // be reported as partial writes if the PostgreSQL transaction rolled back.
            await Sql(db, $"""
                CREATE TABLE {a}.wrong_shape(id int);
                CREATE VIEW {a}.late_invalid_view AS SELECT id FROM {a}.wrong_shape;
                CREATE TABLE {a}.rolled_back_table(id int);
                """);
            await Sql(dst, $"CREATE TABLE {a}.wrong_shape(other int)");
            var rollbackKeys = (await Service.LoadSourceObjectsAsync(source)).Where(k => k.Schema == a &&
                k.Name is "late_invalid_view" or "rolled_back_table").ToHashSet();
            var rollbackRun = await Service.ConvertAsync(source, target, ConvertMode.Schema, new ConvertOptions
            {
                UseTransaction = true,
                ObjectSelection = new(DatabaseObjectType.Table | DatabaseObjectType.View, rollbackKeys)
            });
            Check(rollbackRun.ResultType == ConvertResultType.Error && rollbackRun.Message.Contains("事务已确认回滚") &&
                await Sql(dst, $"SELECT to_regclass('{a}.rolled_back_table')::text") is DBNull,
                "后置 DDL 失败应确认 PostgreSQL 事务回滚：" + rollbackRun.Message);

            await Sql(dst, $"CREATE TABLE {a}.data_only(id int)");
            var dataOnly = await Service.ConvertAsync(source, target, ConvertMode.Data, Tables("data_only"));
            Check(dataOnly.ResultType == ConvertResultType.Information &&
                Equals(8, await Sql(dst, $"SELECT id FROM {a}.data_only")),
                "仅数据模式应在同一个目标连接上检查列并写入已有表：" + dataOnly.Message);

            await Sql(db, $"""
                INSERT INTO {a}.same_name VALUES (11); INSERT INTO {b}.same_name VALUES (22);
                CREATE SEQUENCE {a}.same_sequence START 10;
                CREATE SEQUENCE {b}.same_sequence START 20;
                """);
            var seqPreview = await Service.PreviewAsync(source, target, new ConvertOptions
            {
                SourceSchema = b,
                TargetSchema = unused,
                ObjectSelection = new(DatabaseObjectType.Sequence, null)
            });
            Check(seqPreview.IsSuccess && seqPreview.TranslatedSchemaInfo?.Sequences is [{ StartValue: 20 }],
                "同名序列必须按所属 Schema 查目录：" + seqPreview.Message);
            var taskCenter = new DefaultTaskCenterService();
            var vm = new ConvertViewModel(new ProfileDbConnectionService(null!), Service, taskCenter)
            {
                // Deliberately reverse the defaults stored in the profiles.
                SourceConnection = Endpoint(targetDatabase),
                TargetConnection = Endpoint(config.Database!),
                UseTransaction = true
            };

            static async Task WaitWhileLoading(ConvertEndpointChoice choice)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (choice.IsLoadingDatabases || choice.IsLoadingSchemas)
                    await Task.Delay(15, timeout.Token);
            }

            await WaitWhileLoading(vm.SourceEndpoint);
            await WaitWhileLoading(vm.TargetEndpoint);
            Check(vm.SourceEndpoint.SelectedDatabase == null && vm.TargetEndpoint.SelectedDatabase == null,
                "多库连接不得默认采用连接中的库名。");
            await vm.ExecuteCommand.ExecuteAsync(null);
            Check(taskCenter.Runs.Count == 0, "没有明确数据库时不得开始转换。");

            Check(vm.SourceEndpoint.Databases.Contains(config.Database!) && vm.TargetEndpoint.Databases.Contains(targetDatabase),
                "数据库选择不应受到对象树隐藏内置库的影响。");
            vm.SourceEndpoint.SelectedDatabase = config.Database;
            vm.TargetEndpoint.SelectedDatabase = targetDatabase;
            await WaitWhileLoading(vm.SourceEndpoint);
            await WaitWhileLoading(vm.TargetEndpoint);
            Check(vm.SourceEndpoint.SelectedSchema == null && vm.TargetEndpoint.SelectedSchema == null,
                "有多个 Schema 时不可默认选择。");
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(!vm.HasPreview && vm.PreviewMessage.Contains("源 Schema"), "未选源 Schema 时应禁止预览：" + vm.PreviewMessage);

            vm.SourceEndpoint.SelectedSchema = vm.SourceEndpoint.Schemas.Single(s => s.Name == b);
            vm.TargetEndpoint.SelectedSchema = vm.TargetEndpoint.Schemas.Single(s => s.Name == unused);
            foreach (var kind in vm.ObjectKinds)
                kind.IsSelected = kind.Kind == DatabaseObjectType.Table;
            await vm.LoadSourceObjectsCommand.ExecuteAsync(null);
            Check(vm.VisibleSourceObjects is [{ Key: { Name: "same_name" } key }] && key.Schema == b,
                "源对象目录必须只显示明确选中的源 Schema。");
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview && vm.PreviewTables is [{ Name: "same_name" } table] && table.Schema == unused,
                "目标预览应采用用户选中的目标 Schema。");
            Check(await Sql(dst, $"SELECT to_regclass('{unused}.same_name')::text") is DBNull, "Schema 预览不得写入。");

            vm.SourceEndpoint.SelectedSchema = vm.SourceEndpoint.Schemas.Single(s => s.Name == a);
            Check(!vm.HasPreview && vm.PreviewSql.Length == 0 && vm.VisibleSourceObjects.Count == 0,
                "变更源 Schema 必须作废已加载的清单和预览。");
            vm.SourceEndpoint.SelectedSchema = vm.SourceEndpoint.Schemas.Single(s => s.Name == b);
            await vm.PreviewCommand.ExecuteAsync(null);
            Check(vm.HasPreview, "不加载清单时也必须限定到当前源 Schema，可重新预览。");

            var finished = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            taskCenter.TaskFinished += run => finished.TrySetResult(run);
            await vm.ExecuteCommand.ExecuteAsync(null);
            var moved = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Check(moved.State == TaskRunState.Completed &&
                Equals(22, await Sql(dst, $"SELECT id FROM {unused}.same_name")) &&
                await Sql(dst, $"SELECT to_regclass('{a}.same_name')::text") is DBNull &&
                vm.SourceConnection.Database == targetDatabase && vm.TargetConnection.Database == config.Database,
                "只能从明确选中的库和 Schema 读取并写往目标 Schema，不得改连接配置：" + moved.ResultSummary);

            var wrongSelection = new ConvertOptions
            {
                SourceSchema = b, TargetSchema = unused,
                UseTransaction = true,
                ObjectSelection = new(DatabaseObjectType.Table,
                    new HashSet<ConvertObjectKey> { keys.Single(k => k.Kind == DatabaseObjectType.Table && k.Schema == a) })
            };
            var staleScope = await Service.PreviewAsync(source, target, wrongSelection);
            Check(!staleScope.IsSuccess && staleScope.Message.Contains("源对象"),
                "服务层应拒绝其它 Schema 的过期勾选，而不是扩大范围。");
        }
        finally
        {
            await Sql(db, $"DROP DATABASE {targetDatabase} WITH (FORCE);");
            await Sql(db, $"DROP SCHEMA IF EXISTS {a} CASCADE; DROP SCHEMA IF EXISTS {b} CASCADE;");
        }
    }

    private static async Task<object?> Sqlite(ConnectionItem target, string sql)
    {
        await using var db = new SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = target.Database }.ToString());
        await db.OpenAsync();
        await using var statement = db.CreateCommand();
        statement.CommandText = sql;
        return await statement.ExecuteScalarAsync();
    }

    private static void Check(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}

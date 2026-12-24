using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using DatabaseConverter.Core;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Views;
using DatabaseManager.Avalonia.Views.Workbench;
using Microsoft.Extensions.DependencyInjection;
using SchemaCompareDifferenceType = DatabaseManager.Core.Model.SchemaCompareDifferenceType;

namespace DatabaseManager.Avalonia.Smoke;

public static class P2SmokeHarness
{
    public static async Task RunAsync()
    {
        var output = Path.GetFullPath("artifacts/p2-ui"); Directory.CreateDirectory(output); File.Delete(Path.Combine(output, "passed.txt"));
        var folder = Path.Combine(Path.GetTempPath(), "dbm-p2-ui-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var item = new ConnectionItem { Id = "p2-fixture", Name = "P2 UI 测试", DatabaseType = "Sqlite", Database = Path.Combine(folder, "fixture.db") };
        var connections = new FixtureConnections(item); var query = new DefaultQueryService(connections);
        try
        {
            File.WriteAllBytes(item.Database, []);
            var created = await query.ExecuteStandaloneAsync(item, "CREATE TABLE sample(id INTEGER PRIMARY KEY, phone TEXT, amount INTEGER); INSERT INTO sample VALUES(1,'13812345678',12),(2,'13912345678',25);");
            if (!created.IsSuccess) throw new Exception(created.ErrorMessage);
            await VerifyDateFunctionConversionAsync(item, query);
            await VerifySchemaCompareAsync(item, query, folder);
            var source = await query.ExecuteStandaloneAsync(item, "SELECT * FROM sample");
            var services = new ServiceCollection().AddSingleton<IDbConnectionService>(connections).AddSingleton<IExportImportService>(new DefaultExportImportService(connections)).AddSingleton<IDataEditService>(new DefaultDataEditService(connections)).BuildServiceProvider();
            string sent = "";
            connections.ReadGate = new();
            var queryWindow = new QueryBuilderWindow(services, (_, sql) => sent = sql, item.Name, item.Database);
            queryWindow.Show();
            var loadButton = queryWindow.FindControl<Button>("LoadButton")!;
            if (!queryWindow.IsVisible || loadButton.IsEnabled)
                throw new InvalidOperationException("The workbench must open while its saved connections are loading.");
            connections.ReadGate.SetResult();
            for (int attempt = 0; !loadButton.IsEnabled && attempt < 100; attempt++)
                await Task.Delay(50);
            if (queryWindow.FindControl<ComboBox>("ConnectionBox")?.SelectedItem != item)
                throw new InvalidOperationException("The workbench must select its connection after loading.");
            await Click(queryWindow, "加载对象");
            if (queryWindow.FindControl<ListBox>("AvailableTables")?.ItemCount != 1)
                throw new InvalidOperationException("Builder did not load the fixture table: " + Status(queryWindow));
            await Click(queryWindow, "加入表");
            if (queryWindow.FindControl<ComboBox>("FieldBox")?.ItemCount != 3)
                throw new InvalidOperationException("Builder did not load the fixture columns: " + Status(queryWindow));
            await Click(queryWindow, "添加输出"); await Click(queryWindow, "预览 SQL"); await Click(queryWindow, "送入新查询标签");
            if (!sent.StartsWith("SELECT")) throw new Exception("Builder UI did not produce SQL."); await Capture(queryWindow, "query");
            var field = queryWindow.FindControl<ComboBox>("FieldBox")!;
            field.SelectedItem = "t1.id"; await Click(queryWindow,"添加排序");
            field.SelectedItem = "t1.amount"; await Click(queryWindow,"添加排序");
            queryWindow.FindControl<CheckBox>("DescendingBox")!.IsChecked = true;
            await Click(queryWindow,"送入新查询标签");
            var ordered = await query.ExecuteStandaloneAsync(item,sent);
            if (!ordered.IsSuccess || ordered.Rows[0][0] != "2" || !sent.Contains(".\"amount\" DESC")) throw new Exception("Multi-key descending query returned the wrong order: " + sent);
            queryWindow.FindControl<TextBox>("ViewNameBox")!.Text = "fixture_view";
            field.SelectedItem = "t1.id";
            queryWindow.FindControl<TextBox>("ValueBox")!.Text = "2"; await Click(queryWindow, "添加条件");
            var file = Path.Combine(folder,"query-design.json"); await queryWindow.SaveDesignAsync(file, default);
            var initialDesign = await File.ReadAllTextAsync(file);
            queryWindow.FindControl<TextBox>("ViewNameBox")!.Text = "unrelated";
            for (int n=0;n<15;n++) { await queryWindow.LoadDesignAsync(file, default); await queryWindow.SaveDesignAsync(file, default); }
            if (await File.ReadAllTextAsync(file) != initialDesign) throw new Exception("Repeated design load/save was not stable.");
            await Click(queryWindow,"送入新查询标签");
            if (queryWindow.FindControl<TextBox>("ViewNameBox")!.Text != "fixture_view" || !sent.StartsWith("CREATE VIEW")) throw new Exception("Saved view destination not restored.");
            var stale = initialDesign.Replace("\"amount\"", "\"no_longer_here\"");
            if(stale == initialDesign) throw new Exception("Missing design fixture field.");
            await File.WriteAllTextAsync(file,stale);
            try { await queryWindow.LoadDesignAsync(file, default); throw new Exception("Accepted nonexistent order column."); }
            catch (InvalidOperationException e) when(e.Message.Contains("no_longer_here")) { }
            await queryWindow.SaveDesignAsync(file,default);
            if(await File.ReadAllTextAsync(file)!=initialDesign) throw new Exception("Failed load discarded prior design.");
            var oldDesign = System.Text.Json.Nodes.JsonNode.Parse(initialDesign)!.AsObject();
            oldDesign.Remove("ViewName"); oldDesign.Remove("ViewSchema");
            await File.WriteAllTextAsync(file, oldDesign.ToJsonString());
            await queryWindow.LoadDesignAsync(file,default); await Click(queryWindow,"送入新查询标签");
            if (!sent.StartsWith("SELECT") || !string.IsNullOrEmpty(queryWindow.FindControl<TextBox>("ViewNameBox")!.Text))
                throw new Exception("Legacy design retained an unrelated view destination.");
            queryWindow.FindControl<TextBox>("DatabaseBox")!.Text += ".changed";
            await Click(queryWindow, "添加输出");
            if (queryWindow.FindControl<ComboBox>("FieldBox")!.ItemCount != 0 || !Status(queryWindow).Contains("请选择"))
                throw new Exception("Builder must clear old targets and handle missing fields inside its window: " + Status(queryWindow));
            queryWindow.Close();
            var generator = new TestDataWindow(services, item.Name, item.Database); generator.Show(); await Task.Delay(150);
            await Click(generator, "加载对象"); await Click(generator, "读取字段规则"); await Click(generator, "生成并预览");
            if (!Output(generator).Contains("已生成")) throw new Exception("Generator UI: " + Status(generator)); await Capture(generator, "generator");
            generator.FindControl<TextBox>("DatabaseBox")!.Text += ".changed";
            await Click(generator, "确认写入预览批次");
            if (generator.OwnedWindows.Any() || !Status(generator).Contains("重新生成") || Output(generator).Length != 0)
                throw new Exception("Changed target must discard the generated batch before confirmation.");
            generator.Close();
            var quality = new QualityWindow(services, item.Name, item.Database); quality.Show(); await Task.Delay(150);
            await Click(quality, "加载对象"); await Click(quality, "剖析选中表");
            if (!Output(quality).Contains("已读取全表")) throw new Exception("Quality UI: " + Status(quality)); await Capture(quality, "quality");
            quality.FindControl<TextBox>("LimitBox")!.Text = "2"; await Click(quality, "筛选明细");
            if (!Status(quality).Contains("先剖析")) throw new Exception("Stale quality report remained active.");
            quality.Close();
            var dictionary = new DictionaryWindow(services, item.Name, item.Database); dictionary.Show(); await Task.Delay(150);
            await Click(dictionary, "加载对象"); await Click(dictionary, "生成预览");
            if (!Output(dictionary).Contains("sample")) throw new Exception("Dictionary UI: " + Status(dictionary)); await Capture(dictionary, "dictionary");
            await dictionary.SaveDocumentAsync(Path.Combine(output, "dictionary-window.pdf"), default);
            if (!File.ReadAllText(Path.Combine(output, "dictionary-window.pdf")).StartsWith("%PDF-1.4"))
                throw new Exception("Dictionary window did not export its current document.");
            dictionary.FindControl<TextBox>("TitleBox")!.Text = "不同字典"; await Click(dictionary, "导出文档");
            if (!Status(dictionary).Contains("先生成预览")) throw new Exception("Stale dictionary remained exportable.");
            dictionary.Close();
            var informative = new Window[] { new AiSqlWindow(services, item.Name, item.Database), new ConnectionTransferWindow(services, item.Name, item.Database), new ExternalImportWindow(services, item.Name, item.Database) };
            var informativeNames = new[] { "ai", "transfer", "external" };
            for (int i = 0; i < informative.Length; i++) { informative[i].Show(); await Task.Delay(150); await Capture(informative[i], informativeNames[i]); informative[i].Close(); }
            var mask = new MaskWindow(services, item.Name, item.Database, source); mask.Show(); await Task.Delay(150);
            await Click(mask, "加载对象");
            var maskPanel = ((ScrollViewer)((Grid)mask.Content!).Children[1]).Content as Control;
            var column = maskPanel!.GetVisualDescendants().OfType<TextBox>().First(t => t.Width == 170); column.Text = "phone";
            await Click(mask, "添加 / 更新规则"); await Click(mask, "脱敏预览");
            var grid = mask.GetVisualDescendants().OfType<DataGrid>().FirstOrDefault(g => g.Name == "PreviewGrid");
            // The result grid may not be realized until its tab is selected.
            var resultTabs = mask.GetVisualDescendants().OfType<TabControl>().Single(); resultTabs.SelectedIndex = 1; await Task.Delay(100);
            grid = mask.GetVisualDescendants().OfType<DataGrid>().Single(g => g.Name == "PreviewGrid");
            if (grid.ItemsSource.Cast<PreviewRow>().First().Values[1] != "138****5678") throw new Exception("Mask UI values not masked."); await Capture(mask, "mask");
            mask.FindControl<TextBox>("DatabaseBox")!.Text += ".changed";
            await Click(mask, "导出脱敏 CSV");
            if (!Status(mask).Contains("先重新生成") || grid.ItemsSource != null) throw new Exception("Stale masked data remained exportable.");
            mask.Close();
            await ToolScopeSmokeChecks.RunAsync(item, connections, query, folder, services);
            await ToolImportRouteChecks.RunAsync(item, folder);
            var dashboards = new FixtureDashboard(); dashboards.Save(new DashboardChart { Name = "金额分析", ConnectionName = item.Name, Database = item.Database, Sql = "SELECT phone, amount FROM sample", XColumn = "phone", YColumns = new() { "gross" }, CalculatedFields = new() { new() { Name = "gross", Expression = "[amount]*1.2" } } });
            dashboards.Save(new DashboardChart { Name = "联动分析", ConnectionName = item.Name, Sql = "SELECT phone, amount FROM sample", XColumn = "phone", YColumns = new() { "amount" } });
            dashboards.Save(new DashboardChart { Name = "第二页图表", Page = "第二页", ConnectionName = item.Name, Sql = "SELECT phone, amount FROM sample", XColumn = "phone", YColumns = new() { "amount" } });
            var dashboard = new DashboardWindow(dashboards, query, connections); dashboard.Show(); await Task.Delay(600); await Capture(dashboard, "dashboard");
            var link = dashboard.GetVisualDescendants().OfType<ComboBox>().First(c => c.Tag is DashboardCard); link.SelectedIndex = 0; await Task.Delay(100);
            var charts = dashboard.GetVisualDescendants().OfType<Controls.ChartRenderControl>().ToArray();
            if (charts.Length != 2 || charts.Any(c => c.Chart?.Labels.Count != 1)) throw new Exception("Dashboard linked filtering failed.");
            await ToolExportSmokeChecks.RunAsync(dashboard, Path.Combine(output, "dashboard.html"));
            var refresh = dashboard.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content,"刷新") && b.Tag is DashboardCard);
            var card = (DashboardCard)refresh.Tag!; var originalSql = card.Chart.Sql;
            card.Chart.Sql = "SELECT value FROM missing_fixture_table";
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int n=0;n<100 && card.Refreshing;n++) await Task.Delay(20);
            dashboard.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content,"应用到同名列图表")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (card.RawResult != null || card.Model != null || string.IsNullOrEmpty(card.ErrorText)) throw new Exception("Failed refresh resurrected a stale dashboard chart.");
            card.Chart.Sql = originalSql;
            var pages = dashboard.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "PageSelector"); pages.SelectedItem = "第二页"; await Task.Delay(400);
            if (dashboard.GetVisualDescendants().OfType<Controls.ChartRenderControl>().Single().Chart?.Title != "第二页图表") throw new Exception("Dashboard page selection failed.");
            await Capture(dashboard, "dashboard-page2"); dashboard.Close();
            await VerifySqliteDesignerAndFilesAsync(item, connections, query, folder, Capture);

            var encrypted = new ConnectionItem
            {
                Name = "P2 SQLCipher fixture",
                DatabaseType = "Sqlite",
                Database = Path.Combine(folder, "encrypted.db"),
                Password = "p2-fixture-only",
            };
            File.WriteAllBytes(encrypted.Database, []);
            var encryptedConnections = new FixtureConnections(encrypted);
            var encryptedQuery = new DefaultQueryService(encryptedConnections);
            await VerifySqliteDesignerAndFilesAsync(encrypted, encryptedConnections, encryptedQuery, folder, Capture);
            File.WriteAllText(Path.Combine(output, "passed.txt"), "P2 UI flows passed, including SQLite and SQLCipher table design and file round trips.");
            string Output(Window window) => window.GetVisualDescendants().OfType<Controls.ReadOnlyTextView>().Single(t => t.Name == "OperationOutput").Text ?? "";
            string Status(Window window) => window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "OperationStatus").Text ?? "";
            async Task Click(Window window, string name)
            {
                var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == name);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int tries = 0; !button.IsEnabled && tries < 300; tries++) await Task.Delay(50);
                if (!button.IsEnabled) throw new TimeoutException(name); await Task.Delay(100);
                if (Status(window) == "正在处理…") throw new Exception("UI action did not finish: " + name);
            }
        }
        finally { await query.CloseConnectionAsync(item.Name); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
        async Task Capture(Window window, string name)
        {
            await Task.Delay(150); using var bitmap = new RenderTargetBitmap(new global::Avalonia.PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new global::Avalonia.Vector(96, 96)); bitmap.Render(window); bitmap.Save(Path.Combine(output, name + ".png"), new PngBitmapEncoderOptions());
        }
    }

    private static async Task VerifySchemaCompareAsync(ConnectionItem source, IQueryService query, string folder)
    {
        var target = new ConnectionItem
        {
            Name = "P2 schema comparison target",
            DatabaseType = source.DatabaseType,
            Database = Path.Combine(folder, "schema-target.db"),
        };
        File.WriteAllBytes(target.Database, []);

        var created = await query.ExecuteStandaloneAsync(target,
            "CREATE TABLE sample(id INTEGER PRIMARY KEY, phone TEXT, amount INTEGER);");
        if (!created.IsSuccess) throw new InvalidOperationException(created.ErrorMessage);

        var comparer = new DefaultCompareService();
        var equal = await comparer.CompareSchemaAsync(source, target, DatabaseObjectType.Table);
        if (equal.ErrorMessage is not null || equal.HasDifferences)
            throw new InvalidOperationException(equal.ErrorMessage ?? "Identical SQLite schemas reported differences.");

        foreach (var (connection, indexSql) in new[]
        {
            (source, "CREATE INDEX idx_sample ON sample(phone);"),
            (target, "CREATE INDEX idx_sample ON sample(phone, amount);")
        })
        {
            var result = await query.ExecuteStandaloneAsync(connection, indexSql);
            if (!result.IsSuccess) throw new InvalidOperationException(result.ErrorMessage);
        }

        var changed = await comparer.CompareSchemaAsync(source, target, DatabaseObjectType.Table);
        if (changed.ErrorMessage is not null || !changed.HasDifferences
            || !changed.Differences.SelectMany(d => d.SubDifferences).Any(d => d.DatabaseObjectType == DatabaseObjectType.Index
                && d.DifferenceType == SchemaCompareDifferenceType.Modified))
            throw new InvalidOperationException(changed.ErrorMessage ?? "SQLite index column differences were missed.");
    }

    private static async Task VerifyDateFunctionConversionAsync(ConnectionItem item, IQueryService query)
    {
        var info = new ConnectionInfo { Database = item.Database };
        using var translator = new FunctionTranslator(
            DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, info, new DbInterpreterOption()),
            DbInterpreterHelper.GetDbInterpreter(DatabaseType.Sqlite, info, new DbInterpreterOption()));
        translator.LoadMappings();
        translator.LoadFunctionSpecifications();
        foreach (var (expression, expected) in new[]
        {
            ("DATEADD(DAY,1,'2024-02-28')", "'2024-02-29'"),
            ("DATEDIFF(DAY,'2024-02-28','2024-03-01')", "2"),
            ("DATEPART(YEAR,'2024-02-29')", "'2024'"),
        })
        {
            var sql = translator.GetMappedFunction(expression);
            var result = await query.ExecuteStandaloneAsync(item, $"SELECT ({sql}) = {expected}");
            if (!result.IsSuccess || result.Rows.Count != 1 || result.Rows[0][0] != "1")
                throw new InvalidOperationException($"Date conversion failed for {sql}. Expected {expected}. {result.ErrorMessage}");
        }
    }

    private static async Task VerifySqliteDesignerAndFilesAsync(ConnectionItem item, IDbConnectionService connections,
        IQueryService query, string folder, Func<Window, string, Task> capture)
    {
        const string table = "aot_source";
        const string target = "aot_target";
        var vm = new TableDesignerViewModel(new DefaultTableDesignService(connections));
        Require(await vm.LoadAsync(item.Name, item.Database, table, null, isNew: true), vm.StatusMessage);
        vm.Columns.Add(new TableDesignColumn { Name = "id", DataType = "INTEGER", IsNullable = false });
        vm.Columns.Add(new TableDesignColumn { Name = "value", DataType = "TEXT", IsNullable = false });
        vm.PrimaryKey = new TableDesignKey { Name = "pk_source", Columns = new() { "id" } };

        var window = new TableDesignerWindow(vm);
        window.Show();
        try
        {
            await vm.GeneratePreviewCommand.ExecuteAsync(null);
            Require(vm.PreviewScript.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase), vm.StatusMessage);
            await vm.SaveCommand.ExecuteAsync(null);
            Require(!vm.IsNew && vm.PrimaryKey?.Columns.SequenceEqual(new[] { "id" }) == true && vm.Columns.Count == 2, vm.StatusMessage);
            await RunSqlAsync("INSERT INTO aot_source VALUES (1, '中文, ''quoted'''), (2, 'second');");

            await Task.Delay(100); // Let the visible grid materialize the saved rows.
            Require(vm.Columns.Single(c => c.Name == "id").DataType == "INTEGER" && !vm.HasChanges,
                "Showing existing SQLite columns must not rewrite the declared type or set the dirty flag.");

            vm.Columns.Add(new TableDesignColumn { Name = "note", DataType = "TEXT", DefaultValue = "'added'" });
            await vm.GeneratePreviewCommand.ExecuteAsync(null);
            Require(vm.PreviewScript.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase)
                && vm.PreviewScript.Contains("ADD", StringComparison.OrdinalIgnoreCase)
                && !vm.PreviewScript.Contains("DROP", StringComparison.OrdinalIgnoreCase)
                && !vm.PreviewScript.Contains("ALTER COLUMN", StringComparison.OrdinalIgnoreCase), vm.StatusMessage);
            await vm.SaveCommand.ExecuteAsync(null);
            Require(vm.Columns.Any(c => c.Name == "note"), vm.StatusMessage);
            await capture(window, string.IsNullOrEmpty(item.Password) ? "sqlite-table-designer" : "sqlcipher-table-designer");
        }
        finally
        {
            window.Close();
        }

        await VerifyRowsAsync(table);
        await RunSqlAsync("CREATE TABLE aot_target(id INTEGER PRIMARY KEY, value TEXT NOT NULL, note TEXT);");
        await RunSqlAsync("CREATE VIEW aot_source_view AS SELECT id, value, note FROM aot_source;");

        var files = new DefaultExportImportService(connections);
        foreach (var (format, extension) in new[] { ("CSV", "csv"), ("Excel", "xlsx"), ("JSON", "json"), ("XML", "xml"), ("SQL", "sql") })
        {
            bool isView = format == "CSV";
            string path = Path.Combine(folder, Path.GetFileNameWithoutExtension(item.Database) + "." + extension);
            var export = await files.ExportDataAsync(item, isView ? "aot_source_view" : table, null, isView, format, path);
            Require(export.IsSuccess, $"{format} export failed: {export.Message}");

            if (format == "SQL")
            {
                await RunSqlAsync("DELETE FROM aot_source;");
                string script = await File.ReadAllTextAsync(path);
                Require(script.Contains("\"main\".\"aot_source\""), "SQLite SQL export must explicitly target the main database.");
                await RunSqlAsync(script);
                await VerifyRowsAsync(table);
                continue;
            }

            var preview = await files.PreviewFileAsync(path);
            Require(preview.IsSuccess && preview.Columns.SequenceEqual(new[] { "id", "value", "note" }) && preview.TotalRows == 2,
                $"{format} preview failed: {preview.Message}");
            await RunSqlAsync("DELETE FROM aot_target;");
            if (format == "CSV")
            {
                using var cancelImport = new CancellationTokenSource();
                var previousFile = await File.ReadAllBytesAsync(path);
                var cancelled = await files.ImportDataAsync(item, target, null, path,
                    onFeedback: line => { if (line.Contains("End insert data.")) cancelImport.Cancel(); },
                    cancellationToken: cancelImport.Token);
                Require(cancelled.IsCancelled && !cancelled.IsSuccess
                    && (await RunSqlAsync("SELECT COUNT(*) FROM aot_target")).Rows[0][0] == "0",
                    "Cancellation before the import commit must roll back the staged rows.");

                using var cancelExport = new CancellationTokenSource();
                var stopped = await files.ExportDataAsync(item, table, null, false, format, path,
                    onFeedback: line => { if (line.Contains("End write to file.")) cancelExport.Cancel(); },
                    cancellationToken: cancelExport.Token);
                var currentFile = await File.ReadAllBytesAsync(path);
                Require(stopped.IsCancelled && !stopped.IsSuccess && previousFile.SequenceEqual(currentFile),
                    "Cancellation before export publication must preserve the previous file.");
            }
            var import = await files.ImportDataAsync(item, target, null, path);
            Require(import.IsSuccess, $"{format} import failed: {import.Message}");
            await VerifyRowsAsync(target);
        }

        if (string.IsNullOrEmpty(item.Password))
        {
            // Use the same command path as the import window, with a removed middle mapping.
            var importTaskCenter = new DefaultTaskCenterService();
            var importVm = new ImportViewModel(connections, files, importTaskCenter)
            {
                SelectedConnection = item,
                UseColumnMapping = true,
                FirstRowIsColumnName = false,
            };
            using var waitForImportTables = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (importVm.IsTablesLoading) await Task.Delay(25, waitForImportTables.Token);
            importVm.SelectedTable = importVm.Tables.Single(t => t.Name == target);
            await RunSqlAsync("DELETE FROM aot_target;");
            var mappingFile = Path.Combine(folder, "positional.csv");
            await File.WriteAllTextAsync(mappingFile, "15,skip this,right value\n");
            importVm.SetFilePath(mappingFile);
            await importVm.LoadPreviewAsync();
            Require(importVm.PreviewColumns.SequenceEqual(new[] { "column1", "column2", "column3" }),
                "The import window must preview positional names for headerless files.");
            importVm.ColumnMappings.Clear();
            importVm.ColumnMappings.Add(new ColumnMappingItem { SourceColumn = "column1", TargetColumn = "id" });
            importVm.ColumnMappings.Add(new ColumnMappingItem { SourceColumn = "column3", TargetColumn = "value" });
            var importDone = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            importTaskCenter.TaskFinished += run => importDone.TrySetResult(run);
            await importVm.ImportCommand.ExecuteAsync(null);
            var importedRun = await importDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var rows = (await RunSqlAsync("SELECT id, value, note IS NULL FROM aot_target;")).Rows;
            Require(importedRun.State == TaskRunState.Completed && rows.Count == 1 && rows[0][0] == "15"
                && rows[0][1] == "right value" && rows[0][2] == "1",
                "The import window must execute only the selected positional mappings.");

            var taskCenter = new DefaultTaskCenterService();
            var exportVm = new ExportViewModel(connections, files, taskCenter) { SelectedConnection = item, SelectedFormat = "CSV" };
            using var waitForTables = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (exportVm.IsTablesLoading) await Task.Delay(25, waitForTables.Token);
            exportVm.SelectedTable = exportVm.Tables.Single(t => t.Name == table);
            var destinationDirectory = Directory.CreateDirectory(Path.Combine(folder, "not-an-export.csv"));
            exportVm.FilePath = destinationDirectory.FullName;
            var done = new TaskCompletionSource<TaskRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            taskCenter.TaskFinished += run => done.TrySetResult(run);
            await exportVm.ExportCommand.ExecuteAsync(null);
            var run = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(run.State == TaskRunState.Failed && exportVm.StatusMessage.StartsWith("导出失败")
                && Directory.Exists(destinationDirectory.FullName),
                "The export window and task center must both show failure, without replacing a directory.");
        }

        if (!string.IsNullOrEmpty(item.Password))
        {
            using var databaseFile = new FileStream(item.Database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[16];
            databaseFile.ReadExactly(header);
            Require(!header.AsSpan().SequenceEqual("SQLite format 3\0"u8), "Encrypted fixture must retain the SQLCipher file format.");
        }

        async Task<QueryResult> RunSqlAsync(string sql)
        {
            var result = await query.ExecuteStandaloneAsync(item, sql);
            Require(result.IsSuccess, result.ErrorMessage ?? "SQLite execution failed.");
            return result;
        }

        async Task VerifyRowsAsync(string name)
        {
            var result = await RunSqlAsync($"SELECT id, value, note FROM {name} ORDER BY id;");
            Require(result.Rows.Count == 2 && result.Rows[0].SequenceEqual(new[] { "1", "中文, 'quoted'", "added" })
                && result.Rows[1].SequenceEqual(new[] { "2", "second", "added" }), $"{name} did not preserve its rows.");
        }

        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"{item.Name}: {message}");
        }
    }

    private sealed class FixtureConnections(ConnectionItem item) : IDbConnectionService
    {
        public TaskCompletionSource? ReadGate { get; set; }
        public IReadOnlyList<ConnectionItem> GetConnections() => ReadGate is null ? [item]
            : throw new InvalidOperationException("Workbench startup must read connections asynchronously.");
        public IReadOnlyList<ConnectionItem> GetConnections(string type) => GetConnections();
        public ConnectionItem? GetConnectionById(string id) => item;
        public async Task<IReadOnlyList<ConnectionItem>> GetConnectionsAsync(CancellationToken cancellationToken = default)
        {
            if (ReadGate is not null)
                await ReadGate.Task.WaitAsync(cancellationToken);
            return [item];
        }
        public Task<ConnectionItem?> GetConnectionByIdAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(GetConnectionById(id));
        public Task<IReadOnlyList<string>> TestConnectionAsync(ConnectionItem c, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(new[] { c.Database });
        public Task<string?> SaveAsync(ConnectionItem c, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(IEnumerable<string> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> IsNameExistedAsync(bool add, string? account, string name, string? id, CancellationToken ct = default) => Task.FromResult(false);
    }
    private sealed class FixtureDashboard : IDashboardService
    {
        private readonly List<DashboardChart> _items = new();
        public IReadOnlyList<DashboardChart> GetAll() => _items;
        public void Save(DashboardChart chart) => _items.Add(chart);
        public void Delete(string id) => _items.RemoveAll(c => c.Id == id);
    }
}

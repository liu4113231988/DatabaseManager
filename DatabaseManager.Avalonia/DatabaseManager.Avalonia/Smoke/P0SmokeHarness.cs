using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;
using DatabaseManager.Avalonia.Views;

namespace DatabaseManager.Avalonia.Smoke;

/// <summary>Isolated UI fixtures: no saved database connections or scheduled jobs are executed.</summary>
public static class P0SmokeHarness
{
    public static async Task RunAsync()
    {
        var output = Path.GetFullPath(Path.Combine("artifacts", "p0-ui"));
        Directory.CreateDirectory(output);
        File.Delete(Path.Combine(output, "passed.txt"));
        var folder = Path.Combine(Path.GetTempPath(), "dbm-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var item = new ConnectionItem { Id = Guid.NewGuid().ToString(), Name = "测试连接", DatabaseType = "Sqlite", Database = Path.Combine(folder, "test.db") };
        var connections = new FixtureConnections(item);
        var query = new DefaultQueryService(connections);
        query.NotifyConnected(item.Name);
        try
        {
            var loginConnection = new ConnectionItem { Id = "reports-profile", Name = "权限测试", DatabaseType = "SqlServer", Database = "master" };
            var otherLogin = loginConnection.Clone();
            otherLogin.Id = "other-profile";
            var usersFixture = new FixtureUsers();
            var security = new UserManagementWindow(usersFixture, new FixtureConnections(loginConnection, otherLogin));
            await Capture(security, "user-management", verify: async () =>
            {
                var node = new DbObjectTreeNode
                {
                    Text = "report_reader",
                    PrincipalName = "report_reader",
                    PrincipalKind = DbPrincipalKind.Role,
                    NodeType = DbObjectTreeNodeType.Principal,
                    DatabaseName = "reports",
                };
                await security.OpenPrincipalAsync(loginConnection, node, PrincipalManagementAction.ShowGrants, node.DatabaseName);
                var grid = security.FindControl<DataGrid>("UsersGrid")!;
                var grants = security.GetVisualDescendants().OfType<Controls.ReadOnlyTextView>().Single(t => t.Name == "TxtGrants");
                if (grid.SelectedItem is not DbUserInfo { Name: "report_reader" } || grants.Text?.Contains("GRANT SELECT") != true
                    || security.FindControl<TextBlock>("TxtScope")?.Text != "权限测试 / reports")
                    throw new InvalidOperationException($"Opening permissions from tree failed: selected={(grid.SelectedItem as DbUserInfo)?.Name}, grants={grants.Text}, scope={security.FindControl<TextBlock>("TxtScope")?.Text}");
                var principal = security.FindControl<SelectableTextBlock>("TxtPrincipal")!;
                var details = grants.FindControl<SelectableTextBlock>("TextDisplay")!;
                if (!principal.Text!.Contains("report_reader") || !principal.Text.Contains("role") || grants.Bounds.Height < 180
                    || !details.IsVisible || grants.GetVisualDescendants().OfType<TextBox>().Any())
                    throw new InvalidOperationException("Principal display must name the selected role and fill its output area.");
                var reader = grid.SelectedItem;
                var writer = grid.ItemsSource!.OfType<DbUserInfo>().Single(u=>u.Name=="report_writer");
                grid.SelectedItem = writer;
                await Task.Delay(80);
                if (!principal.Text!.Contains("report_writer") || !string.IsNullOrEmpty(grants.Text) || details.IsVisible
                    || !grants.FindControl<TextBlock>("EmptyText")!.IsVisible || grants.Bounds.Height < 180)
                    throw new InvalidOperationException("Selecting another role must immediately clear old grants, keep its identity and show the empty state.");
                var button = security.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"查看权限"));
                usersFixture.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(80);
                grid.SelectedItem = reader;
                grid.SelectedItem = writer; // A→B→A must also invalidate an older query of the same row.
                usersFixture.Gate.SetResult(("stale grants", null));
                await Task.Delay(100);
                if (!string.IsNullOrEmpty(grants.Text)) throw new InvalidOperationException("A stale grants query must not resurrect results after switching away and back.");
                usersFixture.Gate = null;
                grid.SelectedItem = reader;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(100);
                if (grants.Text != "GRANT SELECT") throw new InvalidOperationException("Explicit fresh query must still show grants.");

            });
            File.WriteAllBytes(item.Database, []);
            await VerifySqlServerLoginMetadataAsync();
            var diagnose = new DiagnoseViewModel(connections, new DefaultDiagnoseService());
            var diagnoseWindow = new DiagnoseWindow(diagnose);
            await Capture(diagnoseWindow, "diagnose-table",
                () => diagnose.TableResults.Add(new TableDiagnoseResultItem("列", "main", "sample", "title", 7, "SELECT title FROM sample")),
                async () =>
                {
                    var grid = diagnoseWindow.GetVisualDescendants().OfType<DataGrid>().Single();
                    var cells = grid.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
                    if (grid.Columns.Count != 7 || !cells.Contains("main.sample.title") || !cells.Contains("7"))
                        throw new InvalidOperationException("Diagnosis result columns did not render their bound values.");
                    diagnoseWindow.FindControl<TabControl>("MainTabs")!.SelectedIndex = 2;
                    diagnose.Logs.Add("日志第一行");
                    diagnose.Logs.Add("完整  日志\t第二行");
                    await Task.Delay(100);
                    var logs = diagnoseWindow.GetVisualDescendants().OfType<Controls.ReadOnlyLogList>().Single();
                    if (!logs.IsHitTestVisible || logs.Bounds.Height < 100 || logs.ItemCount != 2)
                        throw new InvalidOperationException("Operation logs must be a usable, full-height list.");
                    logs.Selection.Select(1);
                    await logs.CopyAsync(false);
                    if (await diagnoseWindow.Clipboard!.TryGetTextAsync() != diagnose.Logs[1])
                        throw new InvalidOperationException("Selected operation log must retain the exact text.");
                    await logs.CopyAsync(true);
                    if (await diagnoseWindow.Clipboard!.TryGetTextAsync() != string.Join(Environment.NewLine, diagnose.Logs))
                        throw new InvalidOperationException("Copy all must preserve the exact log order and text.");
                    diagnoseWindow.FindControl<TabControl>("MainTabs")!.SelectedIndex = 0;
                    await Task.Delay(80);
                });
            // Open every database-menu child using the actual MainWindow click handler.
            var menuSchema = new DefaultDbSchemaService(connections);
            var menuVm = new MainWindowViewModel(menuSchema, connections, query, new DefaultDataEditService(connections),
                new ObjectsExplorerViewModel(menuSchema), new QueryEditorViewModel(query));
            var menuShell = new MainWindow { DataContext = menuVm };
            menuShell.Show();
            try
            {
                await Task.Delay(300);
                var menu = menuShell.GetVisualDescendants().OfType<Menu>()
                    .SelectMany(m => m.Items.OfType<MenuItem>()).Single(m => Equals(m.Header, "数据库"));
                var expected = new[] { typeof(ConvertWindow), typeof(SchemaCompareWindow), typeof(DataCompareWindow), typeof(DiagnoseWindow),
                    typeof(OptimizeWindow), typeof(DependencyWindow), typeof(StatisticWindow), typeof(IndexFragmentationWindow),
                    typeof(BackupWindow), typeof(ExportWindow), typeof(ImportWindow) };
                var children = menu.Items.OfType<MenuItem>().ToArray();
                if (children.Length != expected.Length) throw new InvalidOperationException("Database menu coverage matrix is out of date.");
                var desktop = (Application.Current?.ApplicationLifetime as global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                    ?? throw new InvalidOperationException("Desktop lifetime missing.");
                for (int i=0;i<children.Length;i++)
                {
                    children[i].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    Window? modal = null;
                    while ((modal = desktop.Windows.FirstOrDefault(w => w.Owner == menuShell && w.IsVisible)) is null)
                        await Task.Delay(30,wait.Token);
                    if (modal.GetType() != expected[i]) throw new InvalidOperationException($"Wrong menu child {children[i].Header}: {modal.GetType().Name}.");
                    Console.WriteLine($"Database menu: {children[i].Header} → {modal.GetType().Name}");
                    modal.Close(); await Task.Delay(50);
                }
                var help = menuShell.GetVisualDescendants().OfType<Menu>()
                    .SelectMany(m=>m.Items.OfType<MenuItem>()).Single(m=>Equals(m.Header,"帮助"));
                foreach (var theme in new[] { global::Avalonia.Styling.ThemeVariant.Light, global::Avalonia.Styling.ThemeVariant.Dark })
                {
                    help.Items.OfType<MenuItem>().Single(m=>Equals(m.Header,"关于")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Task.Delay(150);
                    var about = desktop.Windows.OfType<AboutWindow>().Single(w=>w.Owner==menuShell && w.IsVisible);
                    about.RequestedThemeVariant=theme;
                    try
                    {
                        await Task.Delay(100);
                        var scroll=about.FindControl<ScrollViewer>("AboutScroll")!;
                        var version=about.FindControl<SelectableTextBlock>("VersionText")!;
                        if (version.Text?.StartsWith("v")!=true || scroll.Extent.Height>scroll.Viewport.Height+1)
                            throw new InvalidOperationException($"About dialog must show actual version without normal-size overflow: extent {scroll.Extent}, viewport {scroll.Viewport}.");
                        var copy=about.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"复制仓库地址"));
                        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Task.Delay(100);
                        if (await about.Clipboard!.TryGetTextAsync()!="https://github.com/liu4113231988/DatabaseManager")
                            throw new InvalidOperationException("About repository URL copy failed.");
                        using (var bitmap=new RenderTargetBitmap(new PixelSize((int)about.Bounds.Width,(int)about.Bounds.Height),new Vector(96,96)))
                        {
                            bitmap.Render(about);
                            bitmap.Save(Path.Combine(output,$"about-{theme}.png"),new PngBitmapEncoderOptions());
                        }
                        about.Width=420; about.Height=320;
                        await Task.Delay(130);
                        if (scroll.Extent.Height <= scroll.Viewport.Height) throw new InvalidOperationException("Compact About window must retain scroll access to all content.");
                        scroll.ScrollToEnd();
                        await Task.Delay(60);
                        if (scroll.Offset.Y<=0) throw new InvalidOperationException("Compact About window could not reach its final section.");
                    }
                    finally { about.Close(); }
                }
            }
            finally { menuShell.Close(); }

            // Actual selection and confirmation path: row selection must never mean all indexes.
            var indexTarget = new ConnectionItem { Id="dbmenu-index-a", Name="索引夹具", DatabaseType="Postgres", Server="fixture-only", Database="db_a" };
            var secondTarget = indexTarget.Clone(); secondTarget.Id="dbmenu-index-b"; secondTarget.Database="db_b";
            var indexProfiles = new FixtureConnections(indexTarget, secondTarget);
            var indexFixture = new MenuIndexFixture();
            var indexVm = new IndexFragmentationViewModel(indexProfiles, indexFixture);
            var indexWindow = new IndexFragmentationWindow(indexVm);
            await Capture(indexWindow, "index-selection", verify: async () =>
            {
                indexWindow.FindControl<ComboBox>("ComboConnection")!.SelectedItem=indexTarget;
                await indexVm.AnalyzeCommand.ExecuteAsync(null);
                await Task.Delay(80);
                var grid=indexWindow.GetVisualDescendants().OfType<DataGrid>().Single();
                if (indexVm.Results.Count!=2 || indexVm.Results.Any(x=>x.IsSelected) || grid.GetVisualDescendants().OfType<CheckBox>().Count()<2)
                    throw new InvalidOperationException("The index grid must expose actual checkboxes and no implicit bulk selection.");
                grid.SelectedIndex=1; await Task.Delay(80);
                if (indexVm.SelectedResult?.IndexName!="ix_second") throw new InvalidOperationException($"Grid selection not propagated: {indexVm.SelectedResult?.IndexName ?? "none"}");
                var button=indexWindow.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"重建选中索引"));
                if (!button.IsEnabled || button.Command is null || !button.Command.CanExecute(button.CommandParameter)) throw new InvalidOperationException("Rebuild button must have an active command.");
                button.Command.Execute(button.CommandParameter);
                await Task.Delay(150);
                var desktop=Application.Current?.ApplicationLifetime as global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                var confirm=desktop!.Windows.SingleOrDefault(w=>w.Title=="确认索引整理") ?? throw new InvalidOperationException($"Index confirmation not shown: {indexVm.StatusMessage}, busy={indexVm.IsBusy}, selection={indexVm.SelectedResult?.IndexName ?? "none"}");
                var text=string.Join("\n",confirm.GetVisualDescendants().OfType<TextBlock>().Select(b=>b.Text));
                if (!text.Contains("ix_second") || text.Contains("ix_first")) throw new InvalidOperationException("Confirmation must name only the selected index.");
                confirm.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"是")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(100);
                if (!indexFixture.Rebuilt.SequenceEqual(new[]{"ix_second"}) || indexVm.Results.Count!=0)
                    throw new InvalidOperationException("Only the selected row may be rebuilt, followed by invalidation.");
                await indexVm.AnalyzeCommand.ExecuteAsync(null);
                indexWindow.FindControl<ComboBox>("ComboConnection")!.SelectedItem=secondTarget;
                await indexVm.RebuildCommand.ExecuteAsync(null);
                if (indexVm.Results.Count!=0 || indexFixture.Rebuilt.Count!=1)
                    throw new InvalidOperationException("Switching databases must invalidate all old index rows.");
            });
            await SqlCompletionSmokeChecks.RunAsync(output);
            var templateVm = new TemplateManagerViewModel(new DatabaseManager.AppCore.Templating.DefaultTemplateStore(), new DatabaseManager.AppCore.Templating.TemplateEngine());
            await Capture(new TemplateManagerWindow(templateVm), "sql-template-manager", null, async () =>
            {
                var snippet = templateVm.Templates.FirstOrDefault(t => t.Kind == "sql-snippet")
                    ?? throw new InvalidOperationException("Builtin SQL snippets must be listed in the template manager.");
                templateVm.SelectedTemplate = snippet;
                templateVm.PreviewCommand.Execute(null);
                if (templateVm.PreviewText != templateVm.EditingContent)
                    throw new InvalidOperationException("SQL snippet preview must preserve content without variables.");

                var codeTemplate = templateVm.Templates.FirstOrDefault(t => t.Id == "code-csharp-property")
                    ?? throw new InvalidOperationException("Externalized code templates must be listed in the template manager.");
                templateVm.SelectedTemplate = codeTemplate;
                templateVm.PreviewCommand.Execute(null);
                if (!templateVm.PreviewText.Contains("public", StringComparison.Ordinal)
                    || templateVm.PreviewText.Contains("{type}", StringComparison.Ordinal))
                    throw new InvalidOperationException("Sample preview must expand externalized code template variables.");
                await Task.Delay(100);
            });
            await query.ExecuteAsync(item.Name, "CREATE TABLE sample(id INTEGER PRIMARY KEY, title TEXT, payload BLOB); INSERT INTO sample VALUES(1,'测试文本',X'0102');");
            var metadata = new SearchViewModel(new DefaultDbSchemaService(connections));
            metadata.SetConnections([item.Name], item.Name, item.Database);
            var searchWindow = new SearchWindow(metadata);
            await Capture(searchWindow, "metadata-search", verify: async () =>
            {
                var grid = searchWindow.FindControl<DataGrid>("ResultsGrid")!;
                var box = searchWindow.FindControl<TextBox>("TxtKeyword")!;
                var generate = searchWindow.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "生成 SELECT"));
                box.Text = "sample";
                await metadata.SearchCommand.ExecuteAsync(null);
                grid.SelectedItem = metadata.Results.Single(h => h.Kind == SearchObjectKind.Table);
                await Task.Delay(50);
                if (!generate.IsEffectivelyEnabled) throw new InvalidOperationException("Selected current table must enable SELECT.");
                box.Text = "different";
                await Task.Delay(50);
                if (generate.IsEffectivelyEnabled || grid.SelectedItem != null || metadata.Results.Count != 0)
                    throw new InvalidOperationException("Editing the actual keyword box must clear the actionable result.");
            });

            foreach (var theme in new[] { global::Avalonia.Styling.ThemeVariant.Light, global::Avalonia.Styling.ThemeVariant.Dark })
            {
                var taskService = new DefaultTaskCenterService();
                await Capture(new TaskCenterWindow(new TaskCenterViewModel(taskService)) { RequestedThemeVariant = theme }, $"task-center-{theme}-empty");
                // Each production window receives a new transient view model. Do not
                // share a two-way selection binding with the previously closed window.
                var taskView = new TaskCenterViewModel(taskService);
                var taskWindow = new TaskCenterWindow(taskView) { RequestedThemeVariant = theme };
                await Capture(taskWindow, $"task-center-{theme}-live", verify: async () =>
                {
                    var log = taskWindow.FindControl<Controls.ReadOnlyTextView>("LiveLogPanel")!.FindControl<SelectableTextBlock>("TextDisplay")!;
                    var empty = taskWindow.FindControl<Controls.ReadOnlyTextView>("LiveLogPanel")!.FindControl<TextBlock>("EmptyText")!;
                    var panel = taskWindow.FindControl<Controls.ReadOnlyTextView>("LiveLogPanel")!;
                    var scroll = panel.FindControl<ScrollViewer>("TextScroll")!;
                    var grid = taskWindow.GetVisualDescendants().OfType<DataGrid>().First(g => ReferenceEquals(g.ItemsSource, taskView.Runs));
                    if (panel.Bounds.Height < 120 || scroll.Bounds.Height < 100 || !empty.IsVisible || log.IsVisible
                        || panel.GetVisualDescendants().OfType<TextBox>().Any())
                        throw new InvalidOperationException("Empty log must fill the panel, without a focused input control.");
                    var run = taskService.Register("UI monitor", "smoke");
                    var other = taskService.Register("Second monitor", "smoke");
                    try
                    {
                        await Task.Delay(100); // Wait for the actual registered rows to materialize before selecting.
                        grid.SelectedItem = run;
                        await Task.Delay(100);
                        if (!ReferenceEquals(taskView.SelectedRun, run))
                            throw new InvalidOperationException($"Actual task row selection did not bind: grid={(grid.SelectedItem as TaskRun)?.Title}, rows={taskView.Runs.Count}, source count={taskService.Runs.Count}.");
                        run.Report("UI progress sentinel\r\n缩进  保真\t完成");
                        await Task.Run(() =>
                        {
                            for (int i = 0; i < 1000; i++) run.Report($"burst-{i:D4}");
                            run.Report(new string('x', 220));
                            run.Report("中文  \t保真\r\n下一行");
                        });
                        await Task.Delay(150);
                        if (!log.IsVisible || empty.IsVisible || log.Text != run.DisplayLogText
                            || log.Text.Contains("burst-0000") || !log.Text.Contains("burst-0999")
                            || scroll.Extent.Width <= scroll.Viewport.Width || scroll.Extent.Height <= scroll.Viewport.Height)
                            throw new InvalidOperationException($"Live log viewport: shown={log.IsVisible}, empty={empty.IsVisible}, selection={taskView.SelectedRun?.Title}, length={log.Text?.Length}/{run.DisplayLogText.Length}, equals={log.Text==run.DisplayLogText}, old={log.Text?.Contains("burst-0000")}, newest={log.Text?.Contains("burst-0999")}, extent={scroll.Extent}, viewport={scroll.Viewport}, wrap={log.TextWrapping}, horizontal={scroll.HorizontalScrollBarVisibility}");
                        // Select and copy through the real selectable control; input cannot mutate its source.
                        log.Focus();
                        log.SelectAll();
                        if (log.SelectedText != run.DisplayLogText) throw new InvalidOperationException("Selectable log must retain the exact text.");
                        log.Copy();
                        await Task.Delay(100);
                        if (await taskWindow.Clipboard!.TryGetTextAsync() != run.DisplayLogText)
                            throw new InvalidOperationException("Copied task log must preserve original text.");
                        log.RaiseEvent(new global::Avalonia.Input.TextInputEventArgs
                        {
                            RoutedEvent = global::Avalonia.Input.InputElement.TextInputEvent,
                            Text = "not editable",
                        });
                        if (log.Text != run.DisplayLogText) throw new InvalidOperationException("Log content must not accept typed input.");
                        grid.SelectedItem = other;
                        await Task.Delay(100);
                        run.Report("unselected update");
                        other.Report("current log sentinel");
                        await Task.Delay(100);
                        if (log.Text != other.DisplayLogText || log.Text.Contains("unselected update"))
                            throw new InvalidOperationException("Task switches must show only the new selection.");
                        grid.SelectedItem = null;
                        await Task.Delay(100);
                        if (log.IsVisible || !empty.IsVisible || !string.IsNullOrEmpty(log.Text))
                            throw new InvalidOperationException("Clearing selection must not retain the previous task log.");
                        grid.SelectedItem = other;
                        await Task.Delay(100);

                        // The historical tab uses the identical presentation and also keeps empty logs distinguishable.
                        var history = new TaskHistoryEntry { Title = "History fixture", Logs = ["历史日志", "  line\t2"] };
                        var noLog = new TaskHistoryEntry { Title = "Empty history fixture" };
                        taskView.History.Add(history);
                        taskView.History.Add(noLog);
                        taskView.HasHistory = true;
                        taskWindow.FindControl<TabControl>("TaskTabs")!.SelectedIndex = 1;
                        await Task.Delay(120);
                        var historical = taskWindow.FindControl<Controls.ReadOnlyTextView>("HistoryLogPanel")!.FindControl<SelectableTextBlock>("TextDisplay")!;
                        var historyEmpty = taskWindow.FindControl<Controls.ReadOnlyTextView>("HistoryLogPanel")!.FindControl<TextBlock>("EmptyText")!;
                        var historyGrid = taskWindow.GetVisualDescendants().OfType<DataGrid>().Single(g => ReferenceEquals(g.ItemsSource, taskView.History));
                        historyGrid.SelectedItem = history;
                        await Task.Delay(100);
                        if (!historical.IsVisible || historyEmpty.IsVisible || historical.Text != history.LogText)
                            throw new InvalidOperationException("History log must display the exact selected entry.");
                        historical.Focus(); historical.SelectAll(); historical.Copy();
                        await Task.Delay(100);
                        if (await taskWindow.Clipboard!.TryGetTextAsync() != history.LogText)
                            throw new InvalidOperationException("History log must remain copyable.");
                        historyGrid.SelectedItem = noLog;
                        await Task.Delay(100);
                        if (historical.IsVisible || !historyEmpty.IsVisible || !string.IsNullOrEmpty(historical.Text))
                            throw new InvalidOperationException("History without logs must show its empty state.");
                        taskWindow.FindControl<TabControl>("TaskTabs")!.SelectedIndex = 0;
                        await Task.Delay(100);
                    }
                    finally { run.Cts.Dispose(); other.Cts.Dispose(); }
                });
            }
            var documentConnections = new FixtureConnections(item) { ReadGate = new() };
            var documentVm = new ColumnDocumentationViewModel(documentConnections, new DefaultColumnDocumentationService());
            var documentWindow = new ColumnDocumentationWindow(documentVm);
            await Capture(documentWindow, "column-documentation", verify: async () =>
            {
                if (!documentWindow.IsVisible || !documentVm.IsBusy || documentVm.Connections.Count != 0)
                    throw new InvalidOperationException("The document window must stay responsive while reading profiles.");
                documentConnections.ReadGate!.SetResult();
                for (int attempt = 0; documentVm.IsBusy && attempt < 100; attempt++)
                    await Task.Delay(50);
                var selector = documentWindow.FindControl<ComboBox>("ComboConnection");
                if (!ReferenceEquals(selector?.SelectedItem, item))
                    throw new InvalidOperationException("The document window must select its loaded connection.");
                var checkBoxes = documentWindow.GetVisualDescendants().OfType<DataGrid>().Single()
                    .GetVisualDescendants().OfType<CheckBox>().ToArray();
                var comment = checkBoxes.Single(box => ReferenceEquals(box.DataContext, documentVm.Properties[^1]));
                if (!comment.IsEffectivelyEnabled)
                    throw new InvalidOperationException("Document columns must be selectable with one click.");
                comment.IsChecked = false;
                documentVm.FilePath = Path.Combine(folder, "schema.docx");
                await documentVm.GenerateCommand.ExecuteAsync(null);
                if (!File.Exists(documentVm.FilePath))
                    throw new InvalidOperationException(documentVm.StatusMessage);
                using var archive = System.IO.Compression.ZipFile.OpenRead(documentVm.FilePath);
                using var xml = new StreamReader(archive.GetEntry("word/document.xml")!.Open());
                var contents = await xml.ReadToEndAsync();
                if (!contents.Contains(">sample<") || !contents.Contains(">payload<") || contents.Contains(">注释<"))
                    throw new InvalidOperationException("Word output must include schema columns and honor the unchecked options.");
            });
            var tab = new QueryTabViewModel(query, new DefaultDataEditService(connections)) { ConnectionName = item.Name, DatabaseName = item.Database, SqlText = "SELECT * FROM sample" };
            await tab.ExecuteAsync(); tab.PinResultCommand.Execute(null);
            var gridProbe = new DataGrid();
            Controls.ResultGridHelper.RebuildColumns(gridProbe, tab);
            if (gridProbe.Columns.Count != tab.Columns.Count
                || gridProbe.Columns.Any(c => c is not DataGridTemplateColumn))
                throw new InvalidOperationException("Result grid must use reflection-free template columns.");
            await Capture(new RecordEditorWindow(tab, tab.Rows[0], item), "record");
            var compare = new ResultCompareWindow(tab.ResultSnapshots.ToArray());
            await Capture(compare, "compare", verify: () =>
            {
                foreach (var grid in compare.GetVisualDescendants().OfType<DataGrid>())
                {
                    var source = (System.Collections.IList)grid.ItemsSource!;
                    var first = source[0];
                    grid.SelectedItem = first;
                    if (source.IndexOf(first) != 0 || !ReferenceEquals(grid.SelectedItem, first))
                        throw new InvalidOperationException("Snapshot comparison must support stable row selection.");
                }
                return Task.CompletedTask;
            });
            var conflictFixture = await query.ExecuteStandaloneAsync(item,
                "CREATE TABLE conflict_smoke(id INTEGER PRIMARY KEY, note TEXT, nullable_text TEXT);"
                + " INSERT INTO conflict_smoke VALUES (1,'original',NULL),(2,'delete-only','');");
            if (!conflictFixture.IsSuccess)
                throw new InvalidOperationException(conflictFixture.ErrorMessage);
            var conflictTab = new QueryTabViewModel(query, new DefaultDataEditService(connections))
            {
                ConnectionName = item.Name,
                DatabaseName = item.Database,
                SqlText = "SELECT * FROM conflict_smoke ORDER BY id",
                AutoRefreshAfterSave = false,
            };
            await conflictTab.ExecuteAsync();
            conflictTab.ReplaceValues(1, "original", "stale edit", true);
            await query.ExecuteStandaloneAsync(item, "UPDATE conflict_smoke SET nullable_text='other writer' WHERE id=1;");
            await conflictTab.SaveEditsCommand.ExecuteAsync(null);
            if (!conflictTab.HasPendingChanges || !conflictTab.StatusMessage.Contains("修改或删除"))
                throw new InvalidOperationException("A stale NULL in the grid must make save fail while preserving edits.");
            conflictTab.RevertEdits();
            await conflictTab.ExecuteAsync();
            conflictTab.RemoveRowForEdit(conflictTab.Rows.Single(row => row[0] == "2"));
            await conflictTab.SaveEditsCommand.ExecuteAsync(null);
            var savedRows = await query.ExecuteStandaloneAsync(item, "SELECT note FROM conflict_smoke ORDER BY id;");
            if (conflictTab.HasPendingChanges || savedRows.Rows.Count != 1 || savedRows.Rows[0][0] != "original")
                throw new InvalidOperationException("A delete-only save must remove its row without committing the earlier stale edit.");
            await CaptureResultAreaAsync();
            await ResultReadabilityChecks.RunAsync(item, connections, query, output);
            var server = new ConnectionItem { Id = "postgres-profile", Name = "数据库切换测试", DatabaseType = "Postgres", Database = "app_db", Group = "生产环境" };
            var serverConnections = new FixtureConnections(server, item) { ReadGate = new() };
            var serverQuery = new DefaultQueryService(serverConnections);
            var schema = new DefaultDbSchemaService(serverConnections);
            var explorer = new ObjectsExplorerViewModel(schema);
            var mainVm = new MainWindowViewModel(schema, serverConnections, serverQuery,
                new DefaultDataEditService(serverConnections), explorer, new QueryEditorViewModel(serverQuery));
            var initialization = mainVm.InitializeAsync();
            if (initialization.IsCompleted || mainVm.SelectedQueryTab is null || mainVm.Connections.Count != 0)
                throw new InvalidOperationException("The workspace must restore its tabs while saved connections are still loading.");
            serverConnections.ReadGate!.SetResult();
            await initialization;
            var roleFolder = new DbObjectTreeNode { NodeType = DbObjectTreeNodeType.PrincipalFolder, Parent = explorer.FindConnectionNode(server.Name) };
            mainVm.SelectedConnection = server;
            mainVm.CurrentDatabase = "report_db";
            if (mainVm.GetPrincipalManagementDatabase(roleFolder) != "report_db")
                throw new InvalidOperationException("A PostgreSQL role folder must inherit the current database for its connection.");
            var otherServer = server.Clone();
            otherServer.Id = "other-postgres-profile";
            mainVm.SelectedConnection = otherServer;
            mainVm.CurrentDatabase = "other_db";
            if (mainVm.GetPrincipalManagementDatabase(roleFolder) is not null)
                throw new InvalidOperationException("A role folder must not inherit another connection's database.");
            mainVm.SelectedConnection = null;
            await DatabaseDeletionSmokeChecks.RunAsync(output, mainVm, serverConnections);
            await DatabaseManagementSmokeChecks.RunAsync(output, mainVm, serverConnections, item);
            var shell = new MainWindow { DataContext = mainVm };
            var content = shell.Content;
            shell.Content = null;
            var databaseWindow = new Window { DataContext = mainVm, Content = content, Width = 1280, Height = 800 };
            await Capture(databaseWindow, "query-database", () =>
            {
                var node = explorer.FindConnectionNode(server.Name)!;
                serverQuery.NotifyConnected(server.Name);
                foreach (var name in new[] { "app_db", "report_db" })
                    node.Children.Add(new DbObjectTreeNode { Name = name, NodeType = DbObjectTreeNodeType.Database });
                var roles = new DbObjectTreeNode { Name = "不可登录角色", Text = "不可登录角色", NodeType = DbObjectTreeNodeType.PrincipalFolder, PrincipalKind = DbPrincipalKind.Role };
                roles.AddChild(new DbObjectTreeNode { Name = "report_reader", Text = "report_reader", NodeType = DbObjectTreeNodeType.Principal, PrincipalKind = DbPrincipalKind.Role });
                roles.IsLoaded = true;
                roles.IsExpanded = true;
                node.AddChild(roles);
                node.IsConnectionActive = true;
                if (node.Parent is { } group) group.IsExpanded = true;
                node.IsExpanded = true;
                var queryTab = mainVm.OpenSqlInNewTab(server.Name, "SELECT current_database();", server.Database);
                if (queryTab.AvailableDatabases.Count != 2) throw new InvalidOperationException("Database selector fixture failed.");
            }, async () =>
            {
                if (!databaseWindow.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == "report_reader"))
                    throw new InvalidOperationException("The object tree must render a visible role node.");
                var queryTab = mainVm.SelectedQueryTab!;
                var selector = databaseWindow.GetVisualDescendants().OfType<ComboBox>()
                    .Single(c => ReferenceEquals(c.ItemsSource, queryTab.AvailableDatabases));
                if (!selector.IsVisible || !Equals(selector.SelectedItem, "app_db"))
                    throw new InvalidOperationException("Database selector must display its initial context.");
                var borders = selector.GetVisualAncestors().OfType<Border>().ToArray();
                var toolbar = borders.Single(b => b.Name == "MainToolbarPanel");
                var contextGroup = borders.First(b => b.Classes.Contains("toolbar-group"));
                var production = contextGroup.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "生产");
                if (!production.IsEffectivelyVisible)
                    throw new InvalidOperationException("The query toolbar must identify the selected production connection.");
                var toolbarHeight = toolbar.Bounds.Height;
                var contextHeight = contextGroup.Bounds.Height;
                selector.SelectedItem = "report_db";
                await Task.Delay(100);
                if (queryTab.DatabaseName != "report_db") throw new InvalidOperationException("Database selection binding failed.");
                queryTab.IsExecuting = true;
                selector.SelectedItem = "app_db";
                await Task.Delay(100);
                if (queryTab.DatabaseName != "report_db" || !Equals(selector.SelectedItem, "report_db"))
                    throw new InvalidOperationException("Rejected database selection must restore the displayed context.");
                queryTab.IsExecuting = false;
                var otherTab = mainVm.OpenSqlInNewTab(server.Name, "SELECT 2;", "app_db");
                await Task.Delay(100);
                if (!databaseWindow.GetVisualDescendants().OfType<Controls.SqlEditor>()
                    .Any(editor => editor.IsEffectivelyVisible && ReferenceEquals(editor.DataContext, otherTab)
                        && editor.SqlText == "SELECT 2;"))
                    throw new InvalidOperationException("The selected query tab must render its SQL editor and text.");
                if (!ReferenceEquals(selector.DataContext, otherTab) || !Equals(selector.SelectedItem, "app_db"))
                    throw new InvalidOperationException("Toolbar must follow the selected query tab.");
                mainVm.SelectedQueryTab = queryTab;
                await Task.Delay(100);
                if (!Equals(selector.SelectedItem, "report_db"))
                    throw new InvalidOperationException("Switching tabs must preserve each database context.");
                var sqliteTab = mainVm.OpenSqlInNewTab(item.Name, "SELECT 1;", item.Database);
                await Task.Delay(100);
                if (!ReferenceEquals(selector.DataContext, sqliteTab) || selector.IsVisible)
                    throw new InvalidOperationException("The SQLite query tab must hide the database selector.");
                if (production.IsEffectivelyVisible)
                    throw new InvalidOperationException("The production label must follow the query tab rather than the object tree.");
                // Hiding database controls can change the number of wrapped rows on a small display.
                if (contextGroup.Bounds.Height != contextHeight)
                    throw new InvalidOperationException("Query context controls must stay aligned across database types.");
                mainVm.SelectedQueryTab = queryTab;
                await Task.Delay(100);
                if (!selector.IsVisible || !Equals(selector.SelectedItem, "report_db") || toolbar.Bounds.Height != toolbarHeight)
                    throw new InvalidOperationException("Returning to PostgreSQL must restore the database selector without changing the toolbar height.");
                mainVm.CurrentSchema = "public";
                mainVm.SchemaSelectorVisible = true;
                await Task.Delay(100);
                // Semi 的 ComboBox 模板内部也含 TextBox，排除其模板子树，只取工具栏中直接的 Schema 输入框。
                var schemaSelector = toolbar.GetVisualDescendants().OfType<TextBox>()
                    .Single(t => !t.GetVisualAncestors().OfType<ComboBox>().Any());
                if (!schemaSelector.IsEffectivelyVisible || schemaSelector.Text != "public"
                    || schemaSelector.Bounds.Height != selector.Bounds.Height || contextGroup.Bounds.Height != contextHeight)
                    throw new InvalidOperationException("The Schema field must match the database selector height without expanding the context group.");
                mainVm.SchemaSelectorVisible = false;
                databaseWindow.Width = 760;
                await Task.Delay(200);
                var position = selector.TranslatePoint(default, databaseWindow);
                var productionPosition = production.TranslatePoint(default, databaseWindow);
                if (position is null || position.Value.X < 0
                    || position.Value.X + selector.Bounds.Width > databaseWindow.ClientSize.Width
                    || !production.IsEffectivelyVisible || productionPosition is null || productionPosition.Value.X < 0
                    || productionPosition.Value.X + production.Bounds.Width > databaseWindow.ClientSize.Width)
                    throw new InvalidOperationException("Query context and the production label must remain visible in a narrow toolbar.");
                using (var narrow = new RenderTargetBitmap(new global::Avalonia.PixelSize(760, 800), new global::Avalonia.Vector(96, 96)))
                {
                    narrow.Render(databaseWindow);
                    narrow.Save(Path.Combine(output, "query-toolbar-narrow.png"), new PngBitmapEncoderOptions());
                }
                databaseWindow.Width = 1280;
                await Task.Delay(200);
                var autoCommit = databaseWindow.GetVisualDescendants().OfType<CheckBox>()
                    .Single(c => Equals(c.Content, "自动提交"));
                autoCommit.IsChecked = false;
                await Task.Delay(100);
                if (serverQuery.IsAutoCommit(server.Name) || mainVm.QueryEditor.AutoCommit)
                    throw new InvalidOperationException("Manual commit checkbox must update the service mode.");
                queryTab.IsExecuting = true;
                await Task.Delay(100);
                if (autoCommit.IsChecked != false) throw new InvalidOperationException("Execution state refresh must preserve manual mode.");
                queryTab.IsExecuting = false;
                autoCommit.IsChecked = true;
                await Task.Delay(100);
                if (!serverQuery.IsAutoCommit(server.Name) || autoCommit.IsChecked != true)
                    throw new InvalidOperationException("Auto commit checkbox must restore automatic mode.");

                mainVm.SelectedQueryTab = sqliteTab;
                serverQuery.NotifyConnected(item.Name);
                await mainVm.QueryEditor.BeginTransactionAsync();
                await Task.Delay(100);
                var transaction = toolbar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == $"事务：{item.Database}");
                if (!transaction.IsEffectivelyVisible)
                    throw new InvalidOperationException("The active transaction database must be visible in the query toolbar.");
                await mainVm.QueryEditor.RollbackTransactionAsync();
                if (transaction.IsEffectivelyVisible)
                    throw new InvalidOperationException("Rolling back must hide the transaction database label.");
                await serverQuery.CloseConnectionAsync(item.Name);
            });
            await VerifyObjectTreeFilterAsync(mainVm, explorer, server.Name);
            var vm = new ExecutionPlanViewModel(new FixturePlan()) { Connection = item, SqlText = "SELECT * FROM sample" };
            await Capture(new ExecutionPlanWindow(vm), "plan", async () =>
            {
                await vm.ExecuteCommand.ExecuteAsync(null);
                if (vm.PlanNodes.Count == 0 || vm.PlanNodes[0].Operation != "Index Scan")
                    throw new InvalidOperationException("Execution plan must parse fixture rows into nodes.");
            });

            var jsonVm = new DatabaseManager.AppCore.ViewModels.JsonViewerViewModel
            {
                JsonText = "{\"name\":\"orders\",\"columns\":[{\"id\":1,\"nullable\":false}]}",
            };
            await jsonVm.FormatCommand.ExecuteAsync(null);
            await jsonVm.BuildTreeCommand.ExecuteAsync(null);
            if (jsonVm.TreeNodes.Count != 1 || jsonVm.TreeNodes[0].Children.Count != 2
                || jsonVm.TreeNodes[0].Children[1].Children.Count != 1
                || jsonVm.TreeNodes[0].Children[1].Children[0].Children.Count != 2
                || jsonVm.StatusMessage != "已加载 JSON 树。")
                throw new InvalidOperationException("JSON viewer must build the tree with source-generated JSON APIs.");
            foreach (var theme in new[] {global::Avalonia.Styling.ThemeVariant.Light,global::Avalonia.Styling.ThemeVariant.Dark})
            {
                var sampleJson = "{\"value\":\"line\\nnext\\t" + new string('x', 400) + "\"}";
                var viewerVm = new JsonViewerViewModel { JsonText=sampleJson };
                var viewer = new JsonViewerWindow(viewerVm) { Width=640, Height=460, RequestedThemeVariant=theme };
                await Capture(viewer,$"json-detail-{theme}",verify:async()=>
                {
                    var input=viewer.FindControl<TextBox>("JsonInput")!;
                    var tree=viewer.FindControl<TreeView>("JsonTree")!;
                    var detail=viewer.FindControl<Controls.ReadOnlyTextView>("JsonDetail")!;
                    if (input.IsReadOnly || input.Bounds.Height>400 || input.Bounds.Height<120 ||
                        input.GetVisualAncestors().OfType<ScrollViewer>().Any())
                        throw new InvalidOperationException("JSON editor must fill the available space, remain editable, and have only its own scroll surface.");
                    await viewerVm.BuildTreeCommand.ExecuteAsync(null);
                    await Task.Delay(100);
                    var leaf=viewerVm.TreeNodes.Single().Children.Single();
                    tree.GetVisualDescendants().OfType<TreeViewItem>().First().IsExpanded=true;
                    await Task.Delay(80);
                    tree.SelectedItem=leaf;
                    await Task.Delay(100);
                    if (leaf.DisplayText.Length>130 || !leaf.ValueText.Contains("\\n") || detail.Text?.Contains(leaf.ValueText)!=true)
                        throw new InvalidOperationException($"Long JSON detail failed: preview={leaf.DisplayText.Length}, rawLength={leaf.ValueText.Length}, selected={viewerVm.SelectedNode?.Name}, detailLength={detail.Text?.Length}");
                    input.Text="{\"new\":true}";
                    await Task.Delay(100);
                    if (viewerVm.JsonText!=input.Text || viewerVm.TreeNodes.Count!=0 || !string.IsNullOrEmpty(detail.Text))
                        throw new InvalidOperationException("Changing editable source must clear the old tree and detail.");
                    input.Text=sampleJson; await viewerVm.BuildTreeCommand.ExecuteAsync(null);
                    await Task.Delay(100); tree.GetVisualDescendants().OfType<TreeViewItem>().First().IsExpanded=true;
                    await Task.Delay(80); tree.SelectedItem=viewerVm.TreeNodes.Single().Children.Single();
                    await Task.Delay(80);
                });
            }
            using (var raster=new SkiaSharp.SKBitmap(8,6))
            {
                raster.Erase(SkiaSharp.SKColors.CornflowerBlue);
                using var skImage=SkiaSharp.SKImage.FromBitmap(raster);
                using var png=skImage.Encode(SkiaSharp.SKEncodedImageFormat.Png,100);
                string hex=Convert.ToHexString(png.ToArray());
                var imageVm=new ImageViewerViewModel {HexText=string.Join(" \r\n",Enumerable.Range(0,hex.Length/2).Select(i=>hex.Substring(i*2,2)))};
                var imageWindow=new ImageViewerWindow(imageVm) {Width=560,Height=460};
                await Capture(imageWindow,"blob-image-preview",verify:async()=>
                {
                    var input=imageWindow.FindControl<TextBox>("HexInput")!;
                    var shown=imageWindow.FindControl<Image>("PreviewImage")!;
                    if (input.IsReadOnly || input.Bounds.Height < 125 || input.GetVisualAncestors().OfType<ScrollViewer>().Any())
                        throw new InvalidOperationException($"Hex editor must fill its panel, remain editable and have no outer scroller: height={input.Bounds.Height}.");
                    await imageVm.ViewImageCommand.ExecuteAsync(null);
                    for(int i=0;i<100 && shown.Source is null;i++) await Task.Delay(20);
                    if (shown.Source is not Bitmap {PixelSize.Width:8,PixelSize.Height:6} || imageVm.DetectedExtension!="png")
                        throw new InvalidOperationException($"Hex data with whitespace and no prefix must display an actual image: {imageVm.StatusMessage}");
                    input.Text="0x89504e470d0a1a0a";
                    await Task.Delay(60);
                    if (shown.Source is not null || imageVm.ImageBytes is not null)
                        throw new InvalidOperationException("Editing hex input must clear the prior image.");
                    await imageVm.ViewImageCommand.ExecuteAsync(null);
                    for(int i=0;i<100 && !imageVm.StatusMessage.StartsWith("预览失败");i++) await Task.Delay(20);
                    if (shown.Source is not null || !imageVm.StatusMessage.StartsWith("预览失败"))
                        throw new InvalidOperationException("Truncated image cannot report successful preview.");
                    input.Text="0x"+hex; await imageVm.ViewImageCommand.ExecuteAsync(null);
                    for(int i=0;i<100 && shown.Source is null;i++) await Task.Delay(20);
                    if (shown.Source is null) throw new InvalidOperationException("Prefixed hex preview failed.");
                });
            }
            var connect = new ConnectWindow(new ConnectionManagerViewModel(connections), new ConnectionItem { DatabaseType = "Postgres", Name = "SSH 测试", Server = "db.internal", Port = "5432", Ssh = new() { Enabled = true, Host = "bastion.example", UserName = "developer" } });
            connect.Height = 980;
            await Capture(connect, "ssh", () => { foreach (var expander in connect.GetVisualDescendants().OfType<Expander>()) expander.IsExpanded = true; });
            var encrypted = new ConnectionItem
            {
                Name = "SQLite 加密测试", DatabaseType = "Sqlite", Database = Path.Combine(folder, "encrypted.db"),
                Password = "fixture-only-password", RememberPassword = true,
            };
            var encryptedString = new DatabaseInterpreter.Core.SqliteConnectionStringBuilder().BuildConntionString(
                new DatabaseInterpreter.Model.ConnectionInfo { Database = encrypted.Database, Password = encrypted.Password });
            using (var sqlite = new Microsoft.Data.Sqlite.SqliteConnection(encryptedString))
            {
                await sqlite.OpenAsync();
                using var command = sqlite.CreateCommand();
                command.CommandText = "CREATE TABLE sample(id INTEGER)";
                await command.ExecuteNonQueryAsync();
            }
            var encryptedConnect = new ConnectWindow(new ConnectionManagerViewModel(connections), encrypted);
            await Capture(encryptedConnect, "sqlite-encryption", verify: async () =>
            {
                var password = encryptedConnect.GetVisualDescendants().OfType<TextBox>()
                    .Single(t => t.Name == "TxtPassword");
                var user = encryptedConnect.GetVisualDescendants().OfType<TextBox>()
                    .Single(t => t.Name == "TxtUserId");
                var remember = encryptedConnect.GetVisualDescendants().OfType<CheckBox>()
                    .Single(c => c.Name == "ChkRememberPassword");
                if (!password.IsEffectivelyVisible || user.IsEffectivelyVisible || !remember.IsEffectivelyVisible
                    || password.PasswordChar != '*' || password.Text != encrypted.Password || remember.IsChecked != true)
                    throw new InvalidOperationException("SQLite must show a masked password and remember-password option without a user name.");
                var built = (ConnectionItem)typeof(ConnectWindow).GetMethod("BuildConnection",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(encryptedConnect, null)!;
                await new ProfileDbConnectionService(null!).TestConnectionAsync(built);
                var types = encryptedConnect.GetVisualDescendants().OfType<ComboBox>()
                    .Single(c => c.Name == "ComboDatabaseType");
                types.SelectedItem = "DuckDB";
                await Task.Delay(50);
                if (password.IsEffectivelyVisible || !string.IsNullOrEmpty(password.Text))
                    throw new InvalidOperationException("DuckDB must hide and clear the SQLite password.");
                types.SelectedItem = "Sqlite";
                await Task.Delay(50);
                if (!password.IsEffectivelyVisible || !string.IsNullOrEmpty(password.Text))
                    throw new InvalidOperationException("Returning to SQLite must show an empty password field.");
            });
            DefaultScheduleService OpenSchedules() => new(new DefaultTaskCenterService(), connections, query,
                new DefaultBackupService(), new DefaultExportImportService(connections), storageDirectory: folder);
            File.WriteAllText(Path.Combine(folder, "schedules.json"), """
                [{"Id":"p0","Name":"旧计划","ConnectionName":"测试连接","Enabled":false,"LastResult":"完成",
                  "Steps":[{"Name":"步骤","ConnectionName":"测试连接","SqlText":"SELECT 1"}],
                  "Dictionary":{"Objects":["sample"]}}]
                """);
            var schedule = OpenSchedules();
            var window = new ScheduleWindow(schedule, connections);
            void ClickSchedule(string label) => window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Content?.ToString() == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Capture(window, "schedule", verify: async () =>
            {
                var original = schedule.GetAll().Single();
                window.FindControl<DataGrid>("SchedulesGrid")!.SelectedIndex = 0;
                ClickSchedule("编辑");
                await Task.Delay(200);
                window.FindControl<TextBox>("TxtName")!.Text = "更新计划";
                ClickSchedule("重新绑定步骤连接");
                if (Application.Current?.ApplicationLifetime is not global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                    throw new InvalidOperationException("UI smoke requires a classic desktop lifetime.");
                var binding = desktop.Windows.Single(w => w.Title == "重新绑定步骤连接");
                var bindingSource = binding.GetVisualDescendants().OfType<ComboBox>().Single();
                if (bindingSource.SelectedItem is not null)
                    throw new InvalidOperationException("A legacy schedule must not preselect a profile by name.");
                bindingSource.SelectedItem = item;
                binding.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "确认绑定"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(100);
                ClickSchedule("保存");
                var saved = OpenSchedules().GetAll().Single();
                if (original.Name != "旧计划" || saved.Id != "p0" || saved.Name != "更新计划" || saved.Enabled
                    || saved.LastResult != "完成" || saved.Steps.Single().SqlText != "SELECT 1"
                    || saved.Steps.Single().ConnectionId != item.Id || !saved.HasConnectionBindings
                    || !saved.Dictionary.Objects.SequenceEqual(new[] { "sample" }))
                    throw new InvalidOperationException("Editing a legacy schedule must preserve its steps, settings and history.");
                var scheduleFile = Path.Combine(folder, "schedules.json");
                var heldScheduleFile = scheduleFile + ".held";
                window.FindControl<DataGrid>("SchedulesGrid")!.SelectedIndex = 0;
                ClickSchedule("编辑");
                await Task.Delay(100);
                window.FindControl<TextBox>("TxtName")!.Text = "未保存的改名";
                window.FindControl<ComboBox>("ComboScheduleKind")!.SelectedIndex = 1;
                var interval = window.FindControl<TextBox>("TxtIntervalMinutes")!;
                interval.Text = "0"; ClickSchedule("保存");
                if (schedule.GetAll().Single().Name != "更新计划" || interval.Text != "0" ||
                    !window.FindControl<TextBlock>("TxtSummary")!.Text!.Contains("无有效"))
                    throw new InvalidOperationException("Invalid interval must keep the form and not replace the schedule.");
                interval.Text = "10";
                File.Move(scheduleFile, heldScheduleFile);
                Directory.CreateDirectory(scheduleFile);
                try
                {
                    ClickSchedule("保存");
                    if (window.FindControl<TextBlock>("TxtSummary")!.Text?.Contains("保存失败") != true
                        || window.FindControl<TextBox>("TxtName")!.Text != "未保存的改名"
                        || schedule.GetAll().Single().Name != "更新计划")
                        throw new InvalidOperationException("A schedule save error must preserve the form and the active saved plan.");
                }
                finally
                {
                    Directory.Delete(scheduleFile);
                    File.Move(heldScheduleFile, scheduleFile);
                }
                ClickSchedule("保存");
                if (OpenSchedules().GetAll().Single().Name != "未保存的改名")
                    throw new InvalidOperationException("Retrying a failed save must update the same plan.");
                ClickSchedule("新建计划");
            });
            File.WriteAllText(Path.Combine(output, "passed.txt"), "P0 UI fixtures opened and rendered successfully.");
        }
        finally
        {
            await query.CloseConnectionAsync(item.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        // 就地过滤 UI 验证：确认 DisplayChildren 切换后真实 TreeView 只物化匹配分支容器，清空后恢复。
        static async Task VerifyObjectTreeFilterAsync(MainWindowViewModel mainVm, ObjectsExplorerViewModel explorer, string connectionName)
        {
            var shell = new MainWindow { DataContext = mainVm };
            var content = shell.Content;
            shell.Content = null;
            var window = new Window { DataContext = mainVm, Content = content, Width = 1280, Height = 800 };
            window.Show();
            await Task.Delay(250);
            try
            {
                // 裸 Window 承载 MainWindow.Content 时没有 NameScope，按名称在视觉树中查找。
                var filterBox = window.GetVisualDescendants().OfType<TextBox>()
                    .Single(t => t.Name == "TreeFilterBox");
                var tree = window.GetVisualDescendants().OfType<TreeView>()
                    .Single(t => t.Name == "ObjectsTree");
                var connectionNode = explorer.FindConnectionNode(connectionName)
                    ?? throw new InvalidOperationException("The fixture connection node is missing.");

                bool HasVisibleItem(string nodeName) => tree.GetVisualDescendants().OfType<TreeViewItem>()
                    .Any(i => i.IsEffectivelyVisible && i.DataContext is DbObjectTreeNode n && n.Name == nodeName);

                filterBox.Text = "report_reader";
                await Task.Delay(450);
                if (connectionNode.FilteredChildren is null || connectionNode.FilteredChildren.Count != 1)
                    throw new InvalidOperationException("Tree filter must expose only the matching branch.");
                if (!HasVisibleItem("report_reader") || HasVisibleItem("app_db") || HasVisibleItem("report_db"))
                    throw new InvalidOperationException("Filtered object tree must materialize only matching node containers.");

                filterBox.Text = string.Empty;
                await Task.Delay(450);
                if (connectionNode.FilteredChildren is not null)
                    throw new InvalidOperationException("Clearing the filter must restore all children.");
                if (!HasVisibleItem("app_db") || !HasVisibleItem("report_db") || !HasVisibleItem("report_reader"))
                    throw new InvalidOperationException("Clearing the filter must materialize the original node containers.");
            }
            finally
            {
                window.Close();
            }
        }

        async Task Capture(Window window, string name, Action? arrange = null, Func<Task>? verify = null, bool keepOpen = false)
        {
            window.Show(); await Task.Delay(200); arrange?.Invoke(); await Task.Delay(200);
            if (verify is not null) await verify();
            using var bitmap = new RenderTargetBitmap(new global::Avalonia.PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new global::Avalonia.Vector(96,96));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(output, name + ".png"), new PngBitmapEncoderOptions());
            if (!keepOpen) window.Close();
        }

        // 结果区回归：多个结果集时标签条必须排成一行，单元格文字必须垂直居中（两者都曾是实际缺陷）。
        async Task CaptureResultAreaAsync()
        {
            var schemaService = new DefaultDbSchemaService(connections);
            var resultVm = new MainWindowViewModel(schemaService, connections, query,
                new DefaultDataEditService(connections), new ObjectsExplorerViewModel(schemaService),
                new QueryEditorViewModel(query));
            await resultVm.InitializeAsync();
            var shell = new MainWindow { DataContext = resultVm };
            var content = shell.Content;
            shell.Content = null;
            var window = new Window { DataContext = resultVm, Content = content, Width = 1200, Height = 900,
                Title = "结果区点击验证" };
            var queryTab = resultVm.OpenSqlInNewTab(item.Name, "SELECT * FROM sample; SELECT * FROM sample; SELECT * FROM sample;", item.Database)
                ?? throw new InvalidOperationException("The result area fixture could not open a query tab for the test connection.");
            await queryTab.ExecuteAsync();
            await Task.Delay(300);
            if (queryTab.ResultSnapshots.Count != 3)
                throw new InvalidOperationException($"The result area fixture must produce three result sets, got {queryTab.ResultSnapshots.Count}: {queryTab.StatusMessage}");

            // 网格引用在 verify 内赋值（需等窗口 Show 后 DataTemplate 物化），pause 分支随后使用。
            DataGrid? grid = null;
            await Capture(window, "result-tabs", null, async () =>
            {
                // 查询标签的 DataTemplate 物化是异步的，轮询等待网格出现。
                for (int attempt = 0; attempt < 30 && grid is null; attempt++)
                {
                    await Task.Delay(100);
                    grid = window.GetVisualDescendants().OfType<DataGrid>().FirstOrDefault(g => g.Name == "QueryResultGrid");
                }
                if (grid is null)
                    throw new InvalidOperationException($"Result grid not found ({window.GetVisualDescendants().OfType<DataGrid>().Count()} grids rendered).");
                Controls.ResultGridHelper.RebuildColumns(grid, queryTab);
                await Task.Delay(300);

                var strips = window.GetVisualDescendants().OfType<TabControl>().ToArray();
                var strip = strips.FirstOrDefault(t => ReferenceEquals(t.ItemsSource, queryTab.ResultSnapshots))
                    ?? throw new InvalidOperationException($"Result tab strip not found ({strips.Length} tab controls rendered).");
                var headers = strip.GetVisualDescendants().OfType<TabItem>().Where(t => t.IsEffectivelyVisible).ToArray();
                if (headers.Length != 3 || headers.Select(t => Math.Round(t.Bounds.Y)).Distinct().Count() != 1)
                    throw new InvalidOperationException($"Result tabs must stay on a single row instead of wrapping (visible={headers.Length}).");

                var cells = grid.GetVisualDescendants().OfType<DataGridCell>().Where(c => c.IsEffectivelyVisible).ToArray();
                var cell = cells.FirstOrDefault(c => c.GetVisualDescendants().OfType<Control>()
                        .Any(x => x is TextBlock { Text.Length: > 0 } or TextBox { Text.Length: > 0 }))
                    ?? throw new InvalidOperationException(
                        $"No realized result cell with text (cells={cells.Length}, rows={grid.GetVisualDescendants().OfType<DataGridRow>().Count()}, items={grid.ItemsSource?.Cast<object>().Count()}, gridBounds={grid.Bounds.Height}).");
                var body = cell.GetVisualDescendants().OfType<Control>()
                    .First(x => x is TextBlock { Text.Length: > 0 } or TextBox { Text.Length: > 0 });
                var center = body.TranslatePoint(new Point(0, body.Bounds.Height / 2), cell)?.Y;
                if (center is null || Math.Abs(center.Value - cell.Bounds.Height / 2) > 2)
                    throw new InvalidOperationException("Result cell text must be vertically centered inside its row.");

                queryTab.SqlText = "SELECT * FROM sample";
                await queryTab.ExecuteAsync();
                Controls.ResultGridHelper.RebuildColumns(grid, queryTab);
                await Task.Delay(150);
                if (!queryTab.IsResultEditable)
                    throw new InvalidOperationException("Single-table query must be editable: " + queryTab.EditReadOnlyReason);
                cells = grid.GetVisualDescendants().OfType<DataGridCell>().Where(c => c.IsEffectivelyVisible).ToArray();

                TextBox? ActiveEditor() => grid.GetVisualDescendants().OfType<DataGridCell>()
                    .Where(c => c.IsEffectivelyVisible).SelectMany(c => c.GetVisualDescendants().OfType<TextBox>())
                    .FirstOrDefault(t => t.IsEffectivelyVisible);
                var title = cells.SelectMany(c => c.GetVisualDescendants().OfType<TextBlock>())
                    .First(t => t.Text == "测试文本");
                Click(title);
                Click(title); // Clicking the already-selected cell must not start editing either.
                if (grid.SelectedItem is not QueryResultRow editedRow || ActiveEditor() is not null)
                    throw new InvalidOperationException("A normal click must select the row without creating an editor.");

                Click(title, clickCount: 2);
                await Task.Delay(50);
                var editor = ActiveEditor() ?? throw new InvalidOperationException("Double-click must open the active cell editor.");
                editor.Text = "cancelled edit";
                if (!grid.CancelEdit() || editedRow["title"] as string != "测试文本" || queryTab.HasPendingChanges)
                    throw new InvalidOperationException("Cancelling the cell must not modify the row.");

                grid.RaiseEvent(new global::Avalonia.Input.KeyEventArgs
                {
                    RoutedEvent = global::Avalonia.Input.InputElement.KeyDownEvent,
                    Key = global::Avalonia.Input.Key.F2,
                });
                await Task.Delay(50);
                editor = ActiveEditor() ?? throw new InvalidOperationException("F2 must open the active cell editor.");
                editor.Text = "confirmed edit";
                bool committed = grid.CommitEdit();
                if (!committed || editedRow["title"] as string != "confirmed edit" || !queryTab.HasPendingChanges)
                    throw new InvalidOperationException($"Committing the cell must stage the edit (committed={committed}, dirty={queryTab.HasPendingChanges}, editorOpen={ActiveEditor() is not null}).");
                await Task.Delay(50);
                if (ActiveEditor() is not null || !grid.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "confirmed edit"))
                    throw new InvalidOperationException("After editing, the new value must appear as plain text.");
                var stored = await query.ExecuteStandaloneAsync(item, "SELECT title FROM sample WHERE id=1");
                if (!stored.IsSuccess || stored.Rows[0][0] != "测试文本")
                    throw new InvalidOperationException("Confirming the cell must not save to the database before the user clicks Save.");
                queryTab.RevertEdits();
                await Task.Delay(50);
                if (queryTab.HasPendingChanges || !grid.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "测试文本"))
                    throw new InvalidOperationException("Reverting a staged edit must refresh the displayed cell value.");

                // 只读结果（无主键列）：点击 TextBlock 单元格也必须选中所在行，Ctrl+点击第二行必须保留两行选中（多选）。
                grid.SelectedItem = null;
                await query.ExecuteAsync(item.Name, "CREATE TABLE rows2(name TEXT); INSERT INTO rows2 VALUES('行一'),('行二'),('行三');");
                queryTab.SqlText = "SELECT * FROM rows2; SELECT * FROM rows2; SELECT * FROM rows2;";
                await queryTab.ExecuteAsync();
                Controls.ResultGridHelper.RebuildColumns(grid, queryTab);
                await Task.Delay(300);
                var readOnlyCells = grid.GetVisualDescendants().OfType<DataGridCell>().Where(c => c.IsEffectivelyVisible).ToArray();
                var readOnlyCell = readOnlyCells.FirstOrDefault(c => c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Length > 0))
                    ?? throw new InvalidOperationException($"No realized read-only result cell (cells={readOnlyCells.Length}).");
                Click(readOnlyCell.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.Length > 0));
                if (grid.SelectedItem is not QueryResultRow)
                    throw new InvalidOperationException("Clicking a read-only result cell must select its row.");
                Click(readOnlyCell.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text?.Length > 0), clickCount: 2);
                if (grid.BeginEdit() || ActiveEditor() is not null)
                    throw new InvalidOperationException("Read-only query results must never open a cell editor.");

                var dataRows = grid.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(r => r.IsEffectivelyVisible).OrderBy(r => r.Bounds.Y).ToList();
                if (dataRows.Count < 2)
                    throw new InvalidOperationException($"Multi-select probe needs two realized rows (got {dataRows.Count}).");
                var secondRowCell = dataRows[1].GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text?.Length > 0)
                    ?? (Control)dataRows[1];
                Click(secondRowCell, ctrl: true);
                if (grid.SelectedItems.Count != 2)
                    throw new InvalidOperationException($"Ctrl+click must keep both rows selected, got {grid.SelectedItems.Count} (multi-select).");
                // 右键选中的行为由真实点击验证（--pause 模式），事件模拟无法触发框架的 ContextRequested 管线。

                // 选中行必须可见：选中背景不能被行状态背景覆盖（依赖主题 :selected 触发器生效）。
                var selectedCell = grid.GetVisualDescendants().OfType<DataGridCell>()
                    .FirstOrDefault(c => c.IsEffectivelyVisible && c.Classes.Contains(":selected"));
                if (selectedCell is null)
                    throw new InvalidOperationException("The clicked cell must be in the selected visual state.");
            }, keepOpen: Program.SmokeArgs.Contains("--pause"));

            if (Program.SmokeArgs.Contains("--pause"))
            {
                // 真实鼠标点击验证：准备多行只读结果供外部脚本点击（多行才能验证 Ctrl 多选）。
                File.WriteAllText(Path.Combine(output, "pause-started.txt"), $"started {DateTime.Now:HH:mm:ss}");
                if (grid is null)
                    throw new InvalidOperationException("Result grid was not realized; cannot prepare click fixture.");
                await query.ExecuteAsync(item.Name, "CREATE TABLE rows3(id INTEGER PRIMARY KEY, name TEXT); INSERT INTO rows3 VALUES(1,'行一'),(2,'行二'),(3,'行三');");
                queryTab.SqlText = "SELECT * FROM rows3; SELECT * FROM rows3; SELECT * FROM rows3;";
                await queryTab.ExecuteAsync();
                Controls.ResultGridHelper.RebuildColumns(grid, queryTab);
                grid.SelectedItem = null;
                await Task.Delay(500);
                File.WriteAllText(Path.Combine(output, "pause-done.txt"), $"done {DateTime.Now:HH:mm:ss} status={queryTab.StatusMessage}");
            }

            void Click(Control target, bool ctrl = false, int clickCount = 1)
            {
                var modifiers = ctrl
                    ? global::Avalonia.Input.RawInputModifiers.LeftMouseButton | global::Avalonia.Input.RawInputModifiers.Control
                    : global::Avalonia.Input.RawInputModifiers.LeftMouseButton;
                var pointer = new global::Avalonia.Input.Pointer(global::Avalonia.Input.Pointer.GetNextFreeId(), global::Avalonia.Input.PointerType.Mouse, true);
                var position = target.TranslatePoint(new Point(4, 4), window) ?? new Point(4, 4);
                target.RaiseEvent(new global::Avalonia.Input.PointerPressedEventArgs(
                    target, pointer, window, position, 0,
                    new global::Avalonia.Input.PointerPointProperties(modifiers, global::Avalonia.Input.PointerUpdateKind.LeftButtonPressed),
                    ctrl ? global::Avalonia.Input.KeyModifiers.Control : global::Avalonia.Input.KeyModifiers.None, clickCount));
                target.RaiseEvent(new global::Avalonia.Input.PointerReleasedEventArgs(
                    target, pointer, window, position, 0,
                    new global::Avalonia.Input.PointerPointProperties(modifiers, global::Avalonia.Input.PointerUpdateKind.LeftButtonReleased),
                    ctrl ? global::Avalonia.Input.KeyModifiers.Control : global::Avalonia.Input.KeyModifiers.None, global::Avalonia.Input.MouseButton.Left));
            }
        }
    }
    private static async Task VerifySqlServerLoginMetadataAsync()
    {
        // Exercise the SQL Server catalog queries and their row mappers inside the native EXE.
        using var fixture = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        fixture.CreateFunction<int, string>("schema_name", id => id == 1 ? "dbo" : string.Empty);
        await fixture.OpenAsync();
        using var command = fixture.CreateCommand();
        command.CommandText = """
            ATTACH DATABASE ':memory:' AS sys;
            CREATE TABLE sys.databases(name TEXT);
            INSERT INTO sys.databases VALUES ('sales'), ('archive');
            CREATE TABLE sys.schemas(name TEXT);
            INSERT INTO sys.schemas VALUES ('dbo'), ('guest');
            """;
        await command.ExecuteNonQueryAsync();
        var interpreter = new DatabaseInterpreter.Core.SqlServerInterpreter(new(), new());
        var databases = await interpreter.GetDatabasesAsync(fixture);
        var schemas = await interpreter.GetDatabaseSchemasAsync(fixture);
        if (!databases.Select(d => d.Name).SequenceEqual(new[] { "archive", "sales" })
            || schemas.Count != 1 || schemas[0].Name != "dbo" || schemas[0].Schema != "dbo")
            throw new InvalidOperationException("SQL Server database and schema rows must map without dynamic code.");

        command.CommandText = """
            CREATE TABLE sys.tables(object_id INTEGER, schema_id INTEGER, name TEXT);
            INSERT INTO sys.tables VALUES (1, 1, 'orders');
            CREATE TABLE sys.indexes(object_id INTEGER, index_id INTEGER, data_space_id INTEGER, name TEXT);
            INSERT INTO sys.indexes VALUES (1, 1, 7, 'IX_orders');
            CREATE TABLE sys.partition_schemes(data_space_id INTEGER, name TEXT, function_id INTEGER);
            INSERT INTO sys.partition_schemes VALUES (7, 'ps_orders', 3);
            CREATE TABLE sys.index_columns(object_id INTEGER, index_id INTEGER, column_id INTEGER, partition_ordinal INTEGER);
            INSERT INTO sys.index_columns VALUES (1, 1, 2, 1);
            CREATE TABLE sys.columns(object_id INTEGER, column_id INTEGER, name TEXT);
            INSERT INTO sys.columns VALUES (1, 2, 'created_at');
            CREATE TABLE sys.partition_functions(function_id INTEGER, name TEXT, type TEXT, boundary_value_on_right INTEGER);
            INSERT INTO sys.partition_functions VALUES (3, 'pf_orders', 'R', 1), (4, 'pf_numeric', 'R', 0);
            CREATE TABLE sys.destination_data_spaces(partition_scheme_id INTEGER, destination_id INTEGER, data_space_id INTEGER);
            INSERT INTO sys.destination_data_spaces VALUES (7, 1, 11), (7, 2, 12);
            CREATE TABLE sys.filegroups(data_space_id INTEGER, name TEXT);
            INSERT INTO sys.filegroups VALUES (11, 'fg_2025'), (12, 'fg_2026');
            CREATE TABLE sys.partition_parameters(function_id INTEGER, system_type_id INTEGER, user_type_id INTEGER, max_length INTEGER, precision INTEGER, scale INTEGER);
            INSERT INTO sys.partition_parameters VALUES (3, 42, 42, 8, 27, 7), (4, 127, 127, 8, 19, 0);
            CREATE TABLE sys.types(system_type_id INTEGER, user_type_id INTEGER, name TEXT);
            INSERT INTO sys.types VALUES (42, 42, 'datetime2'), (42, 999, 'same_system_type_alias'), (127, 127, 'bigint');
            CREATE TABLE sys.partition_range_values(function_id INTEGER, boundary_id INTEGER, value);
            INSERT INTO sys.partition_range_values VALUES (3, 1, '2025-01-01T01:01:00.1234567'), (3, 2, '2026-01-01T00:00:00.0000001'),
                                                           (4, 1, NULL), (4, 2, -1), (4, 3, 9223372036854775807);
            """;
        await command.ExecuteNonQueryAsync();

        var table = new DatabaseInterpreter.Model.Table { Schema = "dbo", Name = "orders" };
        var scheme = await interpreter.GetPartitionSchemeByTable(fixture, table, true);
        if (scheme is null || scheme.SchemeName != "ps_orders" || scheme.ColumnName != "created_at"
            || scheme.FunctionName != "pf_orders" || scheme.Filegroups.Count != 2)
            throw new InvalidOperationException("SQL Server partition scheme rows must map without dynamic code.");
        var functions = await interpreter.GetPartitionFunctions(fixture, new[] { "pf_orders" }, true);
        if (functions.Count != 1 || functions[0].Name != "pf_orders" || functions[0].Type != "R"
            || !functions[0].IsOnRight || functions[0].Values.Count != 2
            || functions[0].DataTypeInfo?.DataType != "datetime2" || functions[0].DataTypeInfo.Scale != 7
            || functions[0].Values[0] != "2025-01-01T01:01:00.1234567"
            || functions[0].Values[1] != "2026-01-01T00:00:00.0000001")
            throw new InvalidOperationException("SQL Server partition function rows must map without dynamic code.");
        var numeric = (await interpreter.GetPartitionFunctions(fixture, ["pf_numeric"], true)).Single();
        if (numeric.IsOnRight || numeric.DataTypeInfo?.DataType != "bigint" ||
            !numeric.Values.SequenceEqual(new string?[] { null, "-1", "9223372036854775807" }))
            throw new InvalidOperationException("SQL Server partition mapper must preserve null and bigint boundaries.");
        var dateTypes = await interpreter.GetPartitionFunctionDataTypes(fixture, ["pf_orders"]);
        if (dateTypes.Count != 1)
            throw new InvalidOperationException("SQL Server partition data types must not duplicate rows for system type aliases.");
    }

    private sealed class FixtureUsers : DefaultDbUserService, IDbUserService
    {
        internal TaskCompletionSource<(string, string?)>? Gate;
        Task<(List<DbUserInfo>, string?)> IDbUserService.GetUsersAsync(ConnectionItem connection, CancellationToken cancellationToken, string? databaseName, DbPrincipalKind principalKind)
        {
            if (Dispatcher.UIThread.CheckAccess() || connection.Id != "reports-profile" || databaseName != "reports" || principalKind != DbPrincipalKind.Role)
                throw new InvalidOperationException("Principal queries must use the tree scope and run off the UI thread.");
            return Task.FromResult<(List<DbUserInfo>, string?)>(([new() { Name = "report_reader", Kind = "role" }, new() { Name = "report_writer", Kind = "role" }], null));
        }

        Task<(string, string?)> IDbUserService.GetGrantsAsync(ConnectionItem connection, string userName, string? host, CancellationToken cancellationToken, string? databaseName)
        {
            if (Dispatcher.UIThread.CheckAccess() || databaseName != "reports" || userName is not ("report_reader" or "report_writer"))
                throw new InvalidOperationException("Grant queries must use the selected principal and run off the UI thread.");
            return Gate?.Task ?? Task.FromResult<(string, string?)>(("GRANT SELECT", null));
        }
    }

    private sealed class FixturePlan : IExecutionPlanService
    {
        public Task<QueryResult> ExplainAsync(ConnectionItem connection,string sql,bool analyze=false,CancellationToken cancellationToken=default) => Task.FromResult(new QueryResult
        {
            Columns = new[] { "QUERY PLAN" }, Rows = new[] { new[] { "[{\"Plan\":{\"Node Type\":\"Index Scan\",\"Relation Name\":\"sample\",\"Total Cost\":8.2,\"Actual Total Time\":0.03}}]" } },
        });
    }
    private sealed class MenuIndexFixture : IIndexFragmentationService
    {
        public List<string> Rebuilt { get; } = [];
        public Task<IReadOnlyList<IndexFragmentationItem>> GetIndexFragmentationsAsync(ConnectionItem c, IProgress<string>? p=null,CancellationToken ct=default)
            => Task.FromResult<IReadOnlyList<IndexFragmentationItem>>([new(new DatabaseManager.Core.Model.IndexFragmentation{Schema="main",TableName="sample",IndexName="ix_first"},c.Database),new(new DatabaseManager.Core.Model.IndexFragmentation{Schema="main",TableName="sample",IndexName="ix_second"},c.Database)]);
        public Task<IReadOnlyList<IndexRebuildResult>> RebuildIndexesAsync(ConnectionItem c,IReadOnlyList<IndexFragmentationItem> rows,CancellationToken ct=default)
        {
            Rebuilt.AddRange(rows.Select(r=>r.IndexName));
            return Task.FromResult<IReadOnlyList<IndexRebuildResult>>(rows.Select(r=>new IndexRebuildResult(r.Schema,r.TableName,r.IndexName,true,"fixture")).ToArray());
        }
    }
    private sealed class FixtureConnections(ConnectionItem item, params ConnectionItem[] otherItems) : IDbConnectionService
    {
        public TaskCompletionSource? ReadGate { get; init; }
        public IReadOnlyList<ConnectionItem> GetConnections()
        {
            if (ReadGate is not null && Dispatcher.UIThread.CheckAccess())
                throw new InvalidOperationException("Saved profiles must not be read synchronously on the UI thread.");
            return [.. otherItems, item];
        }
        public IReadOnlyList<ConnectionItem> GetConnections(string type) => GetConnections();
        public ConnectionItem? GetConnectionById(string id) => new[]{item}.Concat(otherItems).FirstOrDefault(c=>c.Id==id);
        public async Task<IReadOnlyList<ConnectionItem>> GetConnectionsAsync(CancellationToken cancellationToken = default)
        {
            if (ReadGate is not null)
                await ReadGate.Task.WaitAsync(cancellationToken);
            return [.. otherItems, item];
        }
        public Task<ConnectionItem?> GetConnectionByIdAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(GetConnectionById(id));
        public Task<IReadOnlyList<string>> TestConnectionAsync(ConnectionItem c,CancellationToken ct=default) => Task.FromResult<IReadOnlyList<string>>(new[] { c.Database });
        public Task<string?> SaveAsync(ConnectionItem c,CancellationToken ct=default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(IEnumerable<string> ids,CancellationToken ct=default) => throw new NotSupportedException();
        public Task<bool> IsNameExistedAsync(bool add,string? account,string name,string? id,CancellationToken ct=default) => Task.FromResult(false);
    }
}

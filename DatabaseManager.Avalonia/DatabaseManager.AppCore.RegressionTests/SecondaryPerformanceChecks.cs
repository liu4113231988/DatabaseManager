using System.Text;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Common;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.AppCore.ViewModels;

internal static class SecondaryPerformanceChecks
{
    public static async Task RunAsync()
    {
        VerifyRangeReplaceIfChanged();
        VerifyBadgeCache();
        VerifyCompletionCatalog();
        VerifyLoadedObjectSnapshot();
        VerifyResultCopyFormatter();
        await VerifyQueryTabViewAndExportAsync();
        Console.WriteLine("Secondary performance checks passed.");
    }

    private static void VerifyRangeReplaceIfChanged()
    {
        var first = new DbObjectTreeNode { Name = "a" };
        var second = new DbObjectTreeNode { Name = "b" };
        var collection = new RangeObservableCollection<DbObjectTreeNode>();
        int notifications = 0;
        collection.CollectionChanged += (_, _) => notifications++;

        Check(collection.ReplaceRangeIfChanged(new[] { first, second }) && collection.Count == 2,
            "First batch replacement must populate the collection.");
        Check(notifications == 1, "First batch replacement must emit one notification.");
        Check(!collection.ReplaceRangeIfChanged(new[] { first, second }), "Unchanged content must be skipped.");
        Check(notifications == 1, "Skipped replacement must not notify.");
        Check(collection.ReplaceRangeIfChanged(new[] { second, first }), "Reordered content must notify.");
        Check(notifications == 2, "Reordered replacement must emit one notification.");
    }

    private static void VerifyBadgeCache()
    {
        var folder = new DbObjectTreeNode { Name = "Tables", NodeType = DbObjectTreeNodeType.Folder, IsLoaded = true };
        int badgeNotifications = 0;
        folder.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DbObjectTreeNode.BadgeText) or nameof(DbObjectTreeNode.HasBadge))
                badgeNotifications++;
        };

        var children = Enumerable.Range(0, 25).Select(i => new DbObjectTreeNode { Name = $"t{i}" }).ToArray();
        folder.ReplaceChildren(children);
        Check(folder.BadgeText == "(25)" && folder.HasBadge, "Folder badge must count non-placeholder children.");
        Check(badgeNotifications == 2, "Badge must notify only when its cached text changes.");

        folder.ReplaceChildren(children);
        Check(badgeNotifications == 2, "Replacing with identical children must not re-notify badge.");

        folder.ClearChildren();
        Check(folder.BadgeText == string.Empty && !folder.HasBadge && badgeNotifications == 4,
            "Clearing children must update cached badge once.");
    }

    private static void VerifyCompletionCatalog()
    {
        var connection = new DbObjectTreeNode
        {
            Name = "cat_conn",
            NodeType = DbObjectTreeNodeType.Connection,
            Connection = new ConnectionItem { Name = "cat_conn", DatabaseType = "Postgres", Database = "db1" },
        };
        var database = new DbObjectTreeNode { Name = "db1", NodeType = DbObjectTreeNodeType.Database, DatabaseName = "db1" };
        var schema = new DbObjectTreeNode { Name = "public", NodeType = DbObjectTreeNodeType.Schema, DatabaseName = "db1", Schema = "public" };
        var viewsFolder = new DbObjectTreeNode { Name = "Views", NodeType = DbObjectTreeNodeType.Folder, DatabaseName = "db1", Schema = "public" };

        DbObjectTreeNode MakeTable(string name, DatabaseObjectType objectType = DatabaseObjectType.Table)
            => new()
            {
                Name = name,
                NodeType = DbObjectTreeNodeType.DbObject,
                DatabaseObjectType = objectType,
                DatabaseName = "db1",
                Schema = "public",
            };

        var zTable = MakeTable("z_table");
        var aTable = MakeTable("a_table");
        var aView = MakeTable("a_view", DatabaseObjectType.View);
        var columnFolder = new DbObjectTreeNode { Name = "Columns", NodeType = DbObjectTreeNodeType.ChildFolder, DatabaseName = "db1", Schema = "public" };
        aTable.AddChild(columnFolder);
        columnFolder.AddChild(new DbObjectTreeNode { Name = "id", NodeType = DbObjectTreeNodeType.ChildObject, DatabaseObjectType = DatabaseObjectType.Column });

        viewsFolder.AddChildren([aView]);
        schema.AddChildren([zTable, aTable, viewsFolder]);
        for (int i = 0; i < 500; i++)
            schema.AddChild(MakeTable($"filler_{i:D3}"));
        database.AddChild(schema);
        connection.AddChild(database);
        var otherDatabaseTable = MakeTable("other_table");
        otherDatabaseTable.DatabaseName = "db2";
        connection.AddChild(otherDatabaseTable);

        var catalog = SqlCompletionCatalog.Build([connection], "cat_conn");
        Check(catalog is not null, "Catalog must be built for a known connection.");
        Check(SqlCompletionCatalog.Build([connection], "unknown") is null, "Unknown connection must not produce a catalog.");
        var objects = catalog!.Objects("db1");
        Check(objects.Count == 503, "Catalog must include tables and views.");
        Check(objects[0].Name == "a_table" && objects[1].Name == "a_view" && objects[^1].Name == "z_table",
            "Catalog objects must be sorted by name.");
        Check(catalog.Objects("other_db").Count == 0, "Other database must not leak into catalog.");
        Check(catalog.Objects(null) == objects && catalog.Objects("") == objects,
            "Empty database name must fall back to the connection default database.");
        Check(catalog.Objects("db2").Count == 1 && catalog.Objects("db2")[0] == otherDatabaseTable,
            "Explicit database lookup must still isolate other databases.");

        var resolved = SqlCompletion.ResolveTable([connection], "cat_conn", "db1",
            new SqlCompletionTable("a_table", "public", null, null), catalog);
        Check(ReferenceEquals(resolved, aTable), "Catalog must resolve table by name and schema.");
        Check(ReferenceEquals(SqlCompletion.ResolveTable([connection], "cat_conn", "db1",
            new SqlCompletionTable("a_table", "public", null, null), catalog), aTable),
            "SqlCompletion.ResolveTable must delegate to catalog.");

        var context = new SqlCompletionContext(0, 0, string.Empty, ["t"], true, false, true,
            [new SqlCompletionTable("a_table", "public", null, "t")]);
        Check(ReferenceEquals(SqlCompletion.TableAtDot([connection], "cat_conn", "db1", context, catalog), aTable),
            "Catalog must resolve alias at dot.");
    }

    private static void VerifyLoadedObjectSnapshot()
    {
        var connection = new DbObjectTreeNode { Name = "snap_conn", NodeType = DbObjectTreeNodeType.Connection };
        var database = new DbObjectTreeNode { Name = "db1", NodeType = DbObjectTreeNodeType.Database };
        var schema = new DbObjectTreeNode { Name = "public", NodeType = DbObjectTreeNodeType.Schema };
        var table = new DbObjectTreeNode
        {
            Name = "orders", NodeType = DbObjectTreeNodeType.DbObject,
            DatabaseObjectType = DatabaseObjectType.Table,
        };
        var columns = new DbObjectTreeNode { Name = "Columns", NodeType = DbObjectTreeNodeType.ChildFolder };
        columns.AddChildren(
        [
            new DbObjectTreeNode
            {
                Name = "order_id", NodeType = DbObjectTreeNodeType.ChildObject,
                DatabaseObjectType = DatabaseObjectType.Column,
            },
            new DbObjectTreeNode
            {
                Name = string.Empty, NodeType = DbObjectTreeNodeType.ChildObject,
                DatabaseObjectType = DatabaseObjectType.Column,
            },
        ]);
        var placeholder = new DbObjectTreeNode { Name = "loading", IsPlaceholder = true };
        table.AddChildren([columns, placeholder]);
        schema.AddChild(table);
        database.AddChild(schema);
        connection.AddChild(database);

        // Database/Schema 节点未显式设置 IsLoaded，但子级已物化，应递归收集其下对象与列。
        var snapshot = LoadedObjectNameSnapshot.Build(connection);
        Check(snapshot.ObjectNames.Count == 1 && snapshot.ObjectNames.Contains("orders"),
            "Loaded snapshot must include materialized tables even when ancestors are not marked IsLoaded.");
        Check(snapshot.ColumnNames.Count == 1 && snapshot.ColumnNames.Contains("order_id"),
            "Loaded snapshot must include materialized columns and skip blank names.");
        Check(LoadedObjectNameSnapshot.Build(null).ObjectNames.Count == 0,
            "Missing connection must yield an empty snapshot.");
    }

    private static void VerifyResultCopyFormatter()
    {
        var columns = new[] { "id", "name", "note" };
        var rows = new[]
        {
            new QueryResultRow(columns, ["1", "a,b", "x\"y"]),
            new QueryResultRow(columns, [null, "a\tb", "line1\r\nline2"]),
            new QueryResultRow(columns, ["3", "12.5", "a|b"]),
        };

        string nl = Environment.NewLine;
        string csv = ResultCopyFormatter.Format(ResultCopyFormat.Csv, columns, rows);
        Check(csv == $"id,name,note{nl}1,\"a,b\",\"x\"\"y\"{nl},a\tb,\"line1\r\nline2\"{nl}3,12.5,a|b{nl}",
            "CSV escaping must be preserved.");

        string tsv = ResultCopyFormatter.Format(ResultCopyFormat.Tsv, columns, rows);
        Check(tsv == $"id\tname\tnote{nl}1\ta,b\tx\"y{nl}\ta b\tline1  line2{nl}3\t12.5\ta|b{nl}",
            "TSV escaping must be preserved.");

        string markdown = ResultCopyFormatter.Format(ResultCopyFormat.Markdown, columns, rows);
        Check(markdown == $"| id | name | note |{nl}| --- | --- | --- |{nl}| 1 | a,b | x\"y |{nl}|  | a\tb | line1 line2 |{nl}| 3 | 12.5 | a\\|b |{nl}",
            "Markdown escaping must be preserved.");

        string insert = ResultCopyFormatter.Format(ResultCopyFormat.Insert, columns, rows, "public.t");
        Check(insert == $"INSERT INTO public.t (id, name, note) VALUES (1, 'a,b', 'x\"y');{nl}"
            + $"INSERT INTO public.t (id, name, note) VALUES (NULL, 'a\tb', 'line1\r\nline2');{nl}"
            + $"INSERT INTO public.t (id, name, note) VALUES (3, 12.5, 'a|b');{nl}",
            "INSERT literal formatting must be preserved.");

        string json = ResultCopyFormatter.Format(ResultCopyFormat.Json, columns, rows);
        Check(json.StartsWith('[') && json.EndsWith(nl) && json.Contains("\"id\": \"1\"")
              && json.Contains("\"id\": \"\"") && json.Contains("\"note\": \"line1\\r\\nline2\""),
            "JSON formatting must escape values and preserve structure.");
    }

    private static async Task VerifyQueryTabViewAndExportAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dbm-secondary-perf-{Guid.NewGuid():N}.db");
        var connection = new ConnectionItem { Name = "SecondaryPerf", DatabaseType = "Sqlite", Database = path };
        var service = new DefaultQueryService(new QueryExecutionChecks.Connections(connection));
        var tab = new QueryTabViewModel(service) { ConnectionName = connection.Name, PageSize = 100 };
        try
        {
            File.WriteAllBytes(path, []);
            service.NotifyConnected(connection.Name);
            var created = await service.ExecuteAsync(connection.Name, "CREATE TABLE sample (id INTEGER, val TEXT)");
            Check(created.IsSuccess, created.ErrorMessage ?? "CREATE TABLE");
            var inserted = await service.ExecuteAsync(connection.Name, "INSERT INTO sample VALUES "
                + string.Join(",", Enumerable.Range(1, 20).Select(i => $"({i},'v{i % 3}')")));
            Check(inserted.IsSuccess, inserted.ErrorMessage ?? "INSERT");

            tab.SqlText = "SELECT id, val FROM sample";
            await tab.ExecuteAsync();
            Check(tab.AllRows.Count == 20 && tab.Rows.Count == 20, "Initial view must contain all rows.");

            var reusedRows = tab.AllRows.ToArray();
            await tab.ExecuteAsync();
            Check(tab.AllRows.Count == 20 && ReferenceEquals(tab.AllRows[0], reusedRows[0]),
                "Identical repeated execution must reuse existing row objects.");

            tab.SqlText = "SELECT id AS key_id, val FROM sample";
            await tab.ExecuteAsync();
            Check(tab.Columns.SequenceEqual(new[] { "key_id", "val" }) && tab.AllRows[0][0] == "1",
                "Renamed columns must not reuse rows created under the old column names.");
            tab.SqlText = "SELECT id, val FROM sample";
            await tab.ExecuteAsync();
            Check(tab.Columns.SequenceEqual(new[] { "id", "val" }) && tab.AllRows.Count == 20,
                "Restoring original columns must rebuild rows and columns consistently.");

            tab.SetViewSort(0, false);
            Check(tab.AllRows[0][0] == "1" && tab.AllRows[^1][0] == "20", "Ascending sort must order rows.");
            tab.SetViewSort(0, true);
            Check(tab.AllRows[0][0] == "20" && tab.AllRows[^1][0] == "1", "Descending sort must reverse order.");

            tab.ApplyViewFilter(0, ">", "10");
            Check(tab.VisibleRowCount == 10 && tab.AllRows[0][0] == "20", "Numeric '>' filter must match 10 rows.");
            tab.ApplyViewFilter(0, "包含", "1");
            Check(tab.VisibleRowCount == 11, "Filter replacement must keep one condition per column.");
            tab.ClearViewFilters();
            Check(tab.VisibleRowCount == 20 && tab.AllRows[0][0] == "20", "Clearing filters must preserve sort.");

            tab.PinResultCommand.Execute(null);
            var pinned = tab.ResultSnapshots.FirstOrDefault(s => s.IsPinned);
            Check(pinned is not null && pinned.Result.Rows.Count == 20,
                "PinResult must capture all rows.");

            foreach (var format in new[] { "CSV", "JSON" })
            {
                var exportPath = Path.Combine(Path.GetTempPath(), $"dbm-secondary-export-{Guid.NewGuid():N}.txt");
                try
                {
                    await tab.ExportResultsAsync(exportPath, format);
                    var streamed = await File.ReadAllTextAsync(exportPath);
                    Check(streamed == tab.BuildResultExportText(format),
                        $"Streaming export must match in-memory text for {format}.");

                    // 目标已存在时应原子替换，且不遗留临时文件。
                    await tab.ExportResultsAsync(exportPath, format);
                    Check(await File.ReadAllTextAsync(exportPath) == streamed,
                        $"Re-export must replace the existing target for {format}.");
                    Check(Directory.GetFiles(Path.GetTempPath(), $".{Path.GetFileName(exportPath)}.*.tmp").Length == 0,
                        $"Successful export must not leave temporary files for {format}.");
                }
                finally { File.Delete(exportPath); }
            }

            var exportDirectory = Path.Combine(Path.GetTempPath(), $"dbm-secondary-export-dir-{Guid.NewGuid():N}");
            Directory.CreateDirectory(exportDirectory);
            try
            {
                // 目标路径是目录时最终替换会失败；不得在父目录留下半成品临时文件。
                await tab.ExportResultsAsync(exportDirectory, "CSV");
                Check(tab.StatusMessage.StartsWith("导出失败", StringComparison.Ordinal),
                    "Exporting to a directory path must report failure.");
                Check(Directory.GetFiles(Path.GetTempPath(), $".{Path.GetFileName(exportDirectory)}.*.tmp").Length == 0,
                    "Failed export must clean up the temporary file.");
            }
            finally { Directory.Delete(exportDirectory, recursive: true); }
        }
        finally
        {
            await service.CloseConnectionAsync(connection.Name);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

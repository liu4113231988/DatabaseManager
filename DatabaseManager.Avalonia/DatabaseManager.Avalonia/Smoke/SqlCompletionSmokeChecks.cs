using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Services;
using DatabaseManager.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace DatabaseManager.Avalonia.Smoke;

internal static class SqlCompletionSmokeChecks
{
    public static async Task RunAsync(string output)
    {
        var root = new DbObjectTreeNode { NodeType = DbObjectTreeNodeType.Folder };
        var connection = new DbObjectTreeNode { Name = "completion", NodeType = DbObjectTreeNodeType.Connection,
            Connection = new() { Name = "completion", DatabaseType = "Postgres", Database = "alpha" } };
        root.AddChild(connection);
        AddTable("users", "alpha", true);
        AddTable("users", "alpha", true, "sales");
        AddTable("beta_only", "beta", true);
        AddTable("lazy", "alpha", false);
        AddTable("late", "alpha", false);
        AddTable("settings_lazy", "alpha", false);
        AddTable("outer_scope", "alpha", true, fields: ["shared","outer_id","left_only"]);
        AddTable("inner_scope", "alpha", true, fields: ["shared","inner_id","right_only"]);
        AddTable("join_scope", "alpha", true, fields: ["shared","left_only","right_only"]);
        AddTable("future_scope", "alpha", true, fields: ["future_id"]);
        AddTable("设备测点", "alpha", true, "设备", ["状态 值","时间"]);
        for (int i = 0; i < 100; i++) AddTable($"table_{i:000}", "alpha", true);
        var editor = new SqlEditor { ObjectTreeRoots = new[] { root }, ConnectionName = connection.Name, DatabaseName = "alpha" };
        var window = new Window { Content = editor, Width = 900, Height = 500 };
        var app = (App)Application.Current!;
        var servicesField = typeof(App).GetField("_services", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalServices = app.Services;
        var schema = new CompletionSchema();
        var settingsPath=Path.Combine(output,"completion-settings-fixture.json");
        var settingsService=new DefaultAppSettingsService(settingsPath);
        settingsService.Settings.SqlCompletionMode=SqlCompletionModes.Automatic;
        settingsService.Settings.SqlCompletionReadMetadata=true;
        using var services = new ServiceCollection().AddSingleton<IDbSchemaService>(schema)
            .AddSingleton<IAppSettingsService>(settingsService).BuildServiceProvider();
        servicesField.SetValue(app, services);
        try
        {
            window.Show();
            await Task.Delay(100);
            var textEditor = editor.FindControl<TextEditor>("PART_TextEditor")!;
            void KeyPress(Key key, KeyModifiers mods = KeyModifiers.Control) => textEditor.TextArea.RaiseEvent(
                new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = mods });
            const string mixed = "  select 1;\r\n\t-- old\r\n  \r\nnext;";
            editor.SqlText = mixed;
            textEditor.Select(0,mixed.IndexOf("next",StringComparison.Ordinal));
            KeyPress(Key.K); KeyPress(Key.C);
            Check(textEditor.Text == mixed.Replace("select", "-- select") && textEditor.SelectionLength > 0, "Comment chord: preserve indentation/blank and existing comment; exclude next line.");
            KeyPress(Key.K); KeyPress(Key.C);
            textEditor.Undo(); Check(textEditor.Text == mixed,"Idempotent comment and single undo.");
            editor.SqlText = mixed; textEditor.Select(0, mixed.IndexOf("next",StringComparison.Ordinal));
            KeyPress(Key.K); KeyPress(Key.U);
            Check(textEditor.Text == mixed.Replace("-- old","old"), "Uncomment must not strip ordinary SQL.");
            editor.SqlText = "  select 1;"; textEditor.Select(5,0); KeyPress(Key.OemQuestion);
            Check(textEditor.Text == "  -- select 1;" && textEditor.CaretOffset == 8 && textEditor.SelectionLength == 0, "Toggle must preserve caret in current line.");
            KeyPress(Key.OemQuestion); Check(textEditor.Text=="  select 1;" && textEditor.CaretOffset==5,"Toggle round trip.");
            editor.SqlText = "select 'select x,y from t' as source"; textEditor.Select(8,17);
            KeyPress(Key.K); KeyPress(Key.F);
            Check(textEditor.Text == "select 'select x,y from t' as source", "Selection within SQL literal cannot be reformatted.");
            editor.SqlText = "select a,b from t"; textEditor.Select(3,0);
            KeyPress(Key.K); KeyPress(Key.F);
            Check(textEditor.Text == "select a,b from t", "Selection-only formatting must do nothing without selection.");
            textEditor.Select(0,6); KeyPress(Key.K); KeyPress(Key.D);
            Check(textEditor.SelectionLength==0 && textEditor.Text == DatabaseManager.AppCore.Common.SqlFormatter.Format("select a,b from t",DatabaseType.Postgres), "Explicit document formatting and collapsed selection.");
            textEditor.Undo(); Check(textEditor.Text=="select a,b from t","Document format is undoable.");
            string? OneLine(string sql)
            {
                editor.SqlText=sql; textEditor.Select(0,sql.Length);
                return editor.FormatSelectionForCopy(SqlEditor.SqlCopyAsKind.SingleLine);
            }
            Check(OneLine("select 'a  b', \"column  name\"\r\n  from sample") == "select 'a  b', \"column  name\" from sample",
                "Single-line copy must not rewrite literal or identifier contents.");
            Check(OneLine("update sample set flag=1 -- note\nwhere id=7") is null &&
                OneLine("select 'line one\nline two'") is null && OneLine("select 'a'\n'b'") is null &&
                OneLine("select 1\nGO\nselect 2") is null, "Line-dependent SQL must not be copied as one line.");
            OneLine("select 1\nfrom sample");
            Check(await editor.TryCopySqlAsAsync(SqlEditor.SqlCopyAsKind.SingleLine) && await window.Clipboard!.TryGetTextAsync()=="select 1 from sample", "Safe SQL must reach the clipboard.");
            OneLine("update sample set flag=1 -- note\nwhere id=7");
            Check(!await editor.TryCopySqlAsAsync(SqlEditor.SqlCopyAsKind.SingleLine) && await window.Clipboard!.TryGetTextAsync()=="select 1 from sample", "Rejected SQL must leave the clipboard untouched.");
            const string copySql = "SELECT \"中文\", '\\path'\r\n\t-- 😀";
            editor.SqlText = "-- prefix\n" + copySql + "\n-- suffix";
            textEditor.Select("-- prefix\n".Length, copySql.Length);
            using (var json = JsonDocument.Parse(editor.FormatSelectionForCopy(SqlEditor.SqlCopyAsKind.JsonString)!))
                Check(json.RootElement.GetString() == copySql, "Copy as JSON must preserve the exact SQL selection.");
            textEditor.Select(0, 0);
            Check(editor.FormatSelectionForCopy(SqlEditor.SqlCopyAsKind.JsonString) is null,
                "Copy without a selection must leave the clipboard untouched.");
            const string formatSql = "SELECT 'from a,b and end', $$from, where;$$, 1 -- keep comment\n+2;";
            editor.SqlText = formatSql;
            textEditor.Select(0, 0);
            editor.Format();
            string expectedFormat = DatabaseManager.AppCore.Common.SqlFormatter.Format(formatSql, DatabaseType.Postgres);
            Check(textEditor.Text == expectedFormat && textEditor.Text.Contains("'from a,b and end'")
                && textEditor.Text.Contains("$$from, where;$$") && textEditor.Text.Contains("-- keep comment\n"),
                "The real editor formatting command must preserve literals and line comment boundaries using its connection dialect.");
            textEditor.Undo();
            Check(textEditor.Text == formatSql, "Formatting must be undoable as one edit.");
            const string selection = "select 1+2, 'from, and'";
            editor.SqlText = "-- prefix\n" + selection + "\n-- suffix";
            textEditor.Select("-- prefix\n".Length, selection.Length);
            editor.Format();
            Check(textEditor.Text == "-- prefix\n" + DatabaseManager.AppCore.Common.SqlFormatter.Format(selection, DatabaseType.Postgres) + "\n-- suffix",
                "Selection formatting must preserve text outside the selection.");
            await Show("SEL|");
            var surface = Popup()?.CompletionList.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Name == "CompletionSurface");
            Check(surface?.Background is ISolidColorBrush bg && bg.Color.A == 255 && surface.BorderThickness.Left == 1,
                "Completion must be an opaque bordered surface.");
            var rows = Popup()!.CompletionList.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
            Check(rows.Any(r => Math.Abs(r.Bounds.Height - 28) < 0.1) &&
                rows.Any(r => r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "关键字")),
                "SQL completion must render a compact row with its inline type.");
            await Show("SELECT * FROM |");
            var panel = Popup()!.CompletionList;
            using (var bitmap = new RenderTargetBitmap(new PixelSize((int)panel.Bounds.Width, (int)panel.Bounds.Height)))
            {
                bitmap.Render(panel);
                bitmap.Save(Path.Combine(output, "sql-completion-list.png"), new PngBitmapEncoderOptions());
            }
            Console.WriteLine($"Completion: {panel.Bounds.Width}x{panel.Bounds.Height}, row height {rows[0].Bounds.Height}.");
            Check(panel.Bounds.Height <= 237 && panel.Bounds.Width >= 270, "Completion panel must stay bounded and readable.");
            Check(Items().Any(c => c.Text == "table_099") && Items().All(c => c.Text != "SELECT" && c.Text != "beta_only"),
                "FROM candidates must include all loaded tables from the current database.");
            await Show("SELECT * FROM table_0|");
            textEditor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "9" });
            await Task.Delay(50);
            Check(textEditor.Text == "SELECT * FROM table_09" && Popup()!.CompletionList.CurrentList.Any(c => c.Text == "table_099"),
                "Typing must filter all candidates without the old 80-item cutoff.");
            await Show("SELECT u| FROM public.users u");
            textEditor.TextArea.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "." });
            await Task.Delay(50);
            Check(textEditor.Text == "SELECT u. FROM public.users u" && Items().Any(c => c.Text == "name") && Items().All(c => c.Text != "UNION"),
                "Dot typing must switch to alias fields without accepting a keyword.");
            await Show("SELECT u.na| FROM public.users u");
            Check(Items().Select(c => c.Text).Order().SequenceEqual(new[] { "id", "name", "order details" }), "Alias fields must exclude keywords.");
            Check(Items().All(c => c is ISqlCompletionPresentation p && p.Detail.StartsWith("字段") && c.Description is null), "Column descriptions.");
            Accept("name");
            Check(textEditor.Text == "SELECT u.name FROM public.users u", "Accept alias column without duplicating its prefix.");
            await Show("SELECT u.na|me FROM public.users u");
            Accept("name");
            Check(textEditor.Text == "SELECT u.name FROM public.users u", "Replace the existing identifier suffix.");
            await Show("SELECT u.\"order d|\" FROM public.users u");
            Accept("order details");
            Check(textEditor.Text == "SELECT u.\"order details\" FROM public.users u", "Keep quoted identifiers intact.");
            await Show("SELECT * FROM public.us|");
            Accept("users");
            Check(textEditor.Text == "SELECT * FROM public.users", "Schema prefix must not be duplicated.");
            await Show("SELECT na| FROM public.users");
            Check(Items().Any(c => c.Text == "name"), "Unqualified SELECT column completion.");
            await Show("SELECT na| FROM public.users u JOIN public.table_001 t ON true");
            Accept("name", "t.name");
            Check(textEditor.Text == "SELECT t.name FROM public.users u JOIN public.table_001 t ON true", "JOIN fields must insert the chosen alias.");
            await Show("SELECT i| FROM public.users JOIN sales.users ON true");
            Accept("id", "sales.users.id");
            Check(textEditor.Text == "SELECT sales.users.id FROM public.users JOIN sales.users ON true", "Same-name tables must retain their schema qualification.");
            await Show("SELECT * FROM public.users u WHERE u.|");
            Check(Items().Any(c=>c.Text=="name"),"WHERE alias field completion.");
            await Show("SELECT * FROM public.users u WHERE na|");
            Check(Items().Any(c=>c.Text=="name"),"Unqualified WHERE field completion.");
            await Show("SELECT * FROM public.users u JOIN public.table_001 t ON t.|");
            Check(Items().Any(c=>c.Text=="name"),"JOIN ON alias completion.");
            await Show("SELECT * FROM public.users AS \"User Alias\" WHERE \"User Alias\".|");
            Check(Items().Any(c=>c.Text=="name"),"Quoted alias completion.");
            Popup()?.Close();
            editor.SqlText="SELECT * FROM public.users u WHERE";
            textEditor.CaretOffset=textEditor.Text.Length;
            textEditor.Focus();
            textEditor.TextArea.RaiseEvent(new TextInputEventArgs{RoutedEvent=InputElement.TextInputEvent,Text=" "});
            await WaitFor(()=>Items().Any(c=>c.Text=="name"));
            Check(Items().Any(c=>c.Text=="u" && Equals(c.Content,"u.")),"WHERE whitespace triggers columns and alias.");
            Accept("u","u.");
            await WaitFor(()=>Items().Any(c=>c.Text=="name"));
            Check(textEditor.Text.EndsWith("WHERE u.") && Items().All(c=>c.Text!="WHERE"),"Accept alias immediately opens fields.");
            await Show("SELECT * FROM public.users u JOIN public.table_001 t USING (|)");
            Check(Items().Select(c=>c.Text).Order().SequenceEqual(new[]{"id","name","order details"}),"USING common fields only.");
            await Show("WITH r AS (SELECT id,name AS label FROM public.users) SELECT * FROM r t WHERE t.|");
            Check(Items().Select(c=>c.Text).Order().SequenceEqual(new[]{"id","label"}),"CTE named output fields.");
            await Show("SELECT * FROM (SELECT id AS item_id,name FROM public.users) t WHERE t.|");
            Check(Items().Select(c=>c.Text).Order().SequenceEqual(new[]{"item_id","name"}),"Derived named output fields.");
            await Show("SELECT * FROM (SELECT * FROM public.users) t WHERE t.|");
            Check(Items().Select(c=>c.Text).Order().SequenceEqual(new[]{"id","name","order details"}),"Single-source wildcard fields are inherited.");
            await Show("WITH a AS (SELECT * FROM public.outer_scope), b AS (SELECT * FROM a) SELECT * FROM b t WHERE t.|");
            Check(Items().Any(c=>c.Text=="outer_id")&&Items().All(c=>c.Text!="inner_id"),"Chained CTE wildcard follows physical source.");
            await Show("SELECT * FROM (SELECT * FROM public.users u JOIN public.inner_scope i ON true) t WHERE t.|");
            Check(Items().Any(c=>c.Text=="inner_id")&&Items().Any(c=>c.Text=="name"),"Known multi-source wildcard fields.");
            await Show("SELECT d.| FROM (SELECT o.*, i.* FROM public.outer_scope o JOIN public.inner_scope i ON true) d");
            Check(Items().Any(c=>c.Text=="outer_id")&&Items().Any(c=>c.Text=="inner_id")&&Items().All(c=>c.Text!="shared"),"Duplicate wildcard output is ambiguous.");
            await Show("SELECT d.| FROM (SELECT o.*, i.inner_id AS \"Inner ID\" FROM public.outer_scope o JOIN public.inner_scope i ON true) d");
            Accept("Inner ID");
            Check(textEditor.Text.StartsWith("SELECT d.\"Inner ID\" FROM"),"Mixed wildcard explicit alias retains quoting.");
            await Show("SELECT d.| FROM (SELECT * FROM public.outer_scope o JOIN public.inner_scope i USING (shared)) d");
            Check(Items().Count(c=>c.Text=="shared")==1&&Items().Any(c=>c.Text=="inner_id"),"Two-source USING exposes merged column once.");
            await Show("SELECT d.| FROM (SELECT * FROM public.outer_scope o NATURAL JOIN public.inner_scope i) d");
            Check(Popup() is null,"Unknown merged wildcard is not guessed.");
            await Show("SELECT outer_id AS first_output FROM public.outer_scope UNION SELECT inner_id AS second_output FROM public.inner_scope ORDER BY first|");
            Accept("first_output");
            Check(textEditor.Text.EndsWith("ORDER BY first_output"),"Set ORDER inserts first-branch output.");
            await Show("SELECT outer_id AS first_output FROM public.outer_scope UNION SELECT inner_id AS second_output FROM public.inner_scope ORDER BY second|");
            Check(Items().All(c=>c.Text!="second_output"),"Set ORDER hides second-branch alias.");
            await Show("WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM r WHERE n<3) SELECT r.| FROM r");
            Check(Items().Select(c=>c.Text).SequenceEqual(new[]{"n"}),"Recursive anchor output.");
            await Show("SELECT * FROM public.outer_scope o CROSS JOIN LATERAL(SELECT o.|) d JOIN public.future_scope f ON true");
            Check(Items().Any(c=>c.Text=="outer_id")&&Items().All(c=>c.Text!="future_id"),"LATERAL left-side field completion.");
            await Show("SELECT * FROM public.outer_scope o CROSS JOIN LATERAL(SELECT f.|) d JOIN public.future_scope f ON true");
            Check(Popup() is null,"LATERAL cannot see future joined source.");
            await Show("SELECT * FROM public.outer_scope o WHERE EXISTS (SELECT 1 FROM public.inner_scope i WHERE o.|)");
            Check(Items().Any(c=>c.Text=="outer_id")&&Items().All(c=>c.Text!="inner_id"),"Correlated outer alias exposes outer fields only.");
            Accept("outer_id");
            Check(textEditor.Text.Contains("WHERE o.outer_id)"),"Accept correlated field and preserve inner query suffix.");
            await Show("SELECT * FROM public.outer_scope o WHERE EXISTS (SELECT 1 FROM public.inner_scope o WHERE o.|)");
            Check(Items().Any(c=>c.Text=="inner_id")&&Items().All(c=>c.Text!="outer_id"),"Inner alias shadows outer alias.");
            await Show("SELECT * FROM public.outer_scope o WHERE EXISTS (SELECT 1 FROM public.inner_scope i WHERE out|)");
            Accept("outer_id","o.outer_id");
            Check(textEditor.Text.Contains("WHERE o.outer_id)"),"Outer unqualified candidate inserts safe qualifier.");
            await Show("SELECT * FROM public.outer_scope o JOIN (SELECT o.| FROM public.inner_scope i) d ON true");
            Check(Popup() is null,"Non-LATERAL derived table cannot see enclosing sources.");
            await Show("SELECT * FROM public.outer_scope o JOIN public.inner_scope i ON f.| JOIN public.future_scope f ON true");
            Check(Popup() is null,"Active join ON cannot see subsequent join.");
            await Show("SELECT outer_id AS \"Display Name\" FROM public.outer_scope ORDER BY Dis|");
            Accept("Display Name");
            Check(textEditor.Text.EndsWith("ORDER BY \"Display Name\""),"ORDER BY output alias is accepted using correct quotes.");
            await Show("SELECT outer_id AS output_id FROM public.outer_scope WHERE out|");
            Check(Items().All(c=>c.Text!="output_id"),"WHERE cannot see SELECT output aliases.");
            await Show("SELECT * FROM public.outer_scope o JOIN public.inner_scope i ON true JOIN public.join_scope j USING (|) JOIN public.future_scope f ON true");
            Check(Items().Select(c=>c.Text).Order().SequenceEqual(new[]{"left_only","right_only"}),"Composite USING excludes ambiguous left names and future joins.");
            await Show("SELECT * FROM public.outer_scope o JOIN public.inner_scope i ON true JOIN public.join_scope j USING (left_only, |)");
            Check(Items().Select(c=>c.Text).SequenceEqual(new[]{"right_only"}),"USING excludes existing names.");
            schema.Reset();
            await Show("SELECT * FROM public.unexpanded AS x WHERE x.|");
            await WaitFor(()=>schema.ObjectCalls==1);
            Check(Popup() is null,"Unknown table must not guess fields while exact metadata loads.");
            schema.ObjectPending.SetResult(new[]{new DbObjectTreeNode{Name="unexpanded",Schema="public",DatabaseName="alpha",
                NodeType=DbObjectTreeNodeType.DbObject,DatabaseObjectType=DatabaseObjectType.Table,DbObject=new Table{Name="unexpanded",Schema="public"}}});
            await WaitFor(()=>schema.Calls==1);
            schema.Pending.SetResult(new[]{Column("deferred_id")});
            await WaitFor(()=>Items().Any(c=>c.Text=="deferred_id"));
            await Show("SELECT * FROM public.unexpanded x WHERE x.def|");
            Check(schema.ObjectCalls==1 && schema.Calls==1 && Items().Any(c=>c.Text=="deferred_id"),"Unexpanded object and its columns are cached.");
            await Show("WITH a AS (SELECT * FROM public.unexpanded), b AS (SELECT * FROM a) SELECT * FROM b x WHERE x.|");
            Check(schema.ObjectCalls==1&&schema.Calls==1&&Items().Any(c=>c.Text=="deferred_id"),"Wildcard lineage reuses exact object/column caches.");
            await Show("SELECT d.| FROM (SELECT x.*, o.outer_id AS chosen FROM public.unexpanded x JOIN public.outer_scope o ON true) d");
            Check(schema.ObjectCalls==1&&schema.Calls==1&&Items().Any(c=>c.Text=="deferred_id")&&Items().Any(c=>c.Text=="chosen"),"Mixed derived expansion reuses lazy cache.");


            await Show("INSERT INTO public.outer_scope (shared, |) VALUES (1,2)");
            Check(Items().Select(c=>c.Text).Order().SequenceEqual(new[]{"left_only","outer_id"}),"INSERT target list filters already selected fields.");
            Accept("outer_id");
            Check(textEditor.Text=="INSERT INTO public.outer_scope (shared, outer_id) VALUES (1,2)","Accept INSERT field without qualifier.");
            Popup()?.Close();
            editor.SqlText="INSERT INTO public.outer_scope ";
            textEditor.CaretOffset=textEditor.Text.Length;textEditor.Focus();
            textEditor.TextArea.RaiseEvent(new TextInputEventArgs {RoutedEvent=InputElement.TextInputEvent,Text="("});
            await WaitFor(()=>Items().Any(c=>c.Text=="outer_id"));
            Check(Items().All(c=>c.Text!="SELECT"),"Typing left parenthesis triggers INSERT target field hints.");
            await Show("INSERT INTO \"设备\".\"设备测点\" (\"状态 值\", |) VALUES (1,2)");
            Accept("时间");
            Check(textEditor.Text.Contains("\"状态 值\", 时间)"),"Quoted Chinese target and names are preserved.");
            await Show("SELECT \"设备 t\".状| FROM \"设备\".\"设备测点\" AS \"设备 t\" WHERE 1=1");
            Accept("状态 值");
            Check(textEditor.Text.Contains("\"设备 t\".\"状态 值\""),"Chinese quoted alias accepts special-name field.");
            await Show("UPDATE public.outer_scope o SET shared=1, | FROM public.inner_scope i WHERE o.shared=i.shared");
            Check(Items().Select(c=>c.Content.ToString()).Order().SequenceEqual(new[]{"left_only","outer_id"}),"UPDATE LHS exposes target only without invalid qualifier.");
            Accept("outer_id");
            Check(textEditor.Text.Contains("SET shared=1, outer_id FROM"),"UPDATE LHS inserts bare column.");
            await Show("UPDATE public.outer_scope o SET left_only=i.| FROM public.inner_scope i WHERE o.shared=i.shared");
            Check(Items().Any(c=>c.Text=="inner_id")&&Items().All(c=>c.Text!="outer_id"),"UPDATE RHS source alias.");
            await Show("UPDATE public.outer_scope o SET left_only=(SELECT i.inner_id FROM public.inner_scope i WHERE i.shared=o.|)");
            Check(Items().Any(c=>c.Text=="outer_id")&&Items().All(c=>c.Text!="inner_id"),"UPDATE correlated expression target.");
            await Show("INSERT INTO public.outer_scope AS o(shared,outer_id) VALUES(1,2) ON CONFLICT(shared) DO UPDATE SET outer_id=excluded.|");
            Check(Items().Any(c=>c.Text=="outer_id")&&Items().All(c=>c.Text!="inner_id"),"UPSERT excluded alias resolves target fields.");
            await Show("DELETE FROM public.outer_scope o USING public.inner_scope i WHERE i.|");
            Check(Items().Any(c=>c.Text=="inner_id")&&Items().All(c=>c.Text!="outer_id"),"DELETE USING source alias.");
            await Show("DELETE FROM public.outer_scope o USING public.in| WHERE true");
            Check(Items().Any(c=>c.Text=="inner_scope")&&Items().All(c=>c.Text!="inner_id"),"DELETE USING relation prompt.");
            await Show("INSERT INTO public.outer_scope(shared) VALUES(1) RETURNING o|");
            Check(Items().Any(c=>c.Text=="outer_id"),"INSERT RETURNING target fields.");
            await Show("MERGE INTO public.outer_scope o USING public.inner_scope i ON i.| WHEN MATCHED THEN UPDATE SET left_only='x'");
            Check(Items().Any(c=>c.Text=="inner_id")&&Items().All(c=>c.Text!="outer_id"),"MERGE ON source fields.");
            await Show("SELECT LOW| FROM public.users");
            Check(Items().Any(c=>c.Text=="LOWER"&&c is ISqlCompletionPresentation p&&p.Kind=="函数"&&p.Detail.Contains("LOWER(text)")),"Dialect built-in candidate exposes signature and Chinese type.");
            Accept("LOWER");
            Check(textEditor.Text=="SELECT LOWER() FROM public.users"&&textEditor.CaretOffset=="SELECT LOWER(".Length,"Function acceptance inserts parentheses and places caret inside.");
            await WaitFor(()=>editor.FindControl<Border>("PART_FunctionHintPanel")!.IsVisible);
            Check(editor.FindControl<TextBlock>("PART_FunctionHintText")!.Text!.Contains("参数 1"),"Function parameter help appears in actual editor.");
            await WaitFor(()=>Items().Any(c=>c.Text=="name"));
            textEditor.Undo();
            Check(textEditor.Text=="SELECT LOW FROM public.users","Function acceptance is one undoable edit.");
            await Show("SELECT LOW|ER (u.name) FROM public.users u");
            Accept("LOWER");
            Check(textEditor.Text=="SELECT LOWER (u.name) FROM public.users u"&&textEditor.CaretOffset=="SELECT LOWER (".Length,"Existing whitespace and arguments preserved, no duplicate parentheses.");
            await Show("SELECT NO| FROM public.users");
            Accept("NOW");
            Check(textEditor.Text=="SELECT NOW() FROM public.users"&&textEditor.CaretOffset=="SELECT NOW()".Length,"Zero-argument built-in places caret after parentheses.");
            await Show("SELECT COALESCE(u.name, ROUND(u.id, |)) FROM public.users u");
            await WaitFor(()=>editor.FindControl<Border>("PART_FunctionHintPanel")!.IsVisible&&editor.FindControl<TextBlock>("PART_FunctionHintText")!.Text!.Contains("ROUND"));
            Check(editor.FindControl<TextBlock>("PART_FunctionHintText")!.Text!.Contains("参数 2"),"Nested second-argument signature.");
            Check(Items().Any(c=>c.Text=="id"),"Inside function argument source columns remain available.");
            KeyPress(Key.Escape,KeyModifiers.None);
            await WaitFor(()=>!editor.FindControl<Border>("PART_FunctionHintPanel")!.IsVisible&&Popup() is null);
            await Show("SELECT COALESCE(u.name, 'alpha,b|eta') FROM public.users u");
            await WaitFor(()=>editor.FindControl<Border>("PART_FunctionHintPanel")!.IsVisible&&editor.FindControl<TextBlock>("PART_FunctionHintText")!.Text!.Contains("COALESCE"));
            Check(editor.FindControl<TextBlock>("PART_FunctionHintText")!.Text!.Contains("参数 2")&&Popup() is null,"Literal comma preserves signature but never opens completion in a literal.");
            await Show("SELECT * FROM public.users WHERE id IS N|");
            Check(Items().All(c=>c.Text!="name"&&c.Text!="LOWER")&&Items().Any(c=>c.Text=="NOT NULL"),"IS only offers valid predicate forms.");
            Accept("NOT NULL");
            Check(textEditor.Text.EndsWith("id IS NOT NULL"),"Predicate accepts multiword form without identifier quoting.");
            await Show("SELECT * FROM public.users WHERE id IS NOT |");
            Check(Items().Any(c=>c.Text=="NULL")&&Items().All(c=>c.Text!="AND"&&c.Text!="name"),"IS NOT alternatives.");
            await Show("SELECT * FROM public.users WHERE id NOT |");
            Check(Items().Any(c=>c.Text=="ILIKE")&&Items().All(c=>c.Text!="name"),"Infix NOT uses PostgreSQL predicate names.");
            await Show("SELECT * FROM public.users WHERE id BETWEEN 1 |");
            Check(Items().Select(c=>c.Text).SequenceEqual(new[]{"AND"}),"BETWEEN separator is unambiguous.");
            await Show("SELECT * FROM public.users WHERE id |");
            Accept("IS NULL");
            Check(textEditor.Text.EndsWith("id IS NULL"),"Completed operand suggests meaningful conditions.");
            Popup()?.Close();
            editor.SqlText="SELECT * FROM public.users WHERE name LIKE";
            textEditor.CaretOffset=textEditor.Text.Length;textEditor.Focus();
            textEditor.TextArea.RaiseEvent(new TextInputEventArgs{RoutedEvent=InputElement.TextInputEvent,Text=" "});
            await WaitFor(()=>Items().Any(c=>c.Text=="LOWER"));
            Check(Items().Any(c=>c.Text=="name"),"LIKE whitespace triggers functions and appropriate field expressions.");
            await Show("SELECT CAST(u.id AS NU|) FROM public.users u");
            Check(Items().Any(c=>c.Text=="NUMERIC"&&c is ISqlCompletionPresentation p&&p.Kind=="类型")&&Items().All(c=>c.Text!="name"&&c.Text!="LOWER"),"CAST AS shows type names instead of fields/functions.");
            Accept("NUMERIC");
            Check(textEditor.Text=="SELECT CAST(u.id AS NUMERIC) FROM public.users u","CAST type acceptance.");
            await Show("SELECT COUNT(|) FROM public.users");
            Check(Items().Any(c=>c.Text=="*"),"COUNT argument offers all rows.");
            await Show("-- SELECT u.|");
            Check(Popup() is null, "No completion in comments.");
            await Show("SELECT 'u.na|");
            Check(Popup() is null, "No completion in string literals.");

            schema.Reset();
            await Show("SELECT x.| FROM public.lazy AS x");
            await WaitFor(()=>schema.Calls==1);
            Check(schema.Calls == 1 && Popup() is null, "Column loading must be asynchronous and single-flight.");
            schema.Pending.SetResult(new[] { Column("lazy_id") });
            await WaitFor(() => Items().Any(c => c.Text == "lazy_id"));
            var list = Popup()!.CompletionList;
            using (var bitmap = new RenderTargetBitmap(new PixelSize(Math.Max(1, (int)list.Bounds.Width), Math.Max(1, (int)list.Bounds.Height))))
            {
                bitmap.Render(list);
                bitmap.Save(Path.Combine(output, "sql-completion.png"), new PngBitmapEncoderOptions());
            }
            await Show("SELECT x.la| FROM public.lazy x");
            Check(schema.Calls == 1 && Items().Any(c => c.Text == "lazy_id"), "Reuse loaded alias metadata.");

            schema.Reset();
            await Show("WITH a AS (SELECT * FROM public.late) SELECT x.| FROM a x");
            await WaitFor(()=>schema.Calls==1);
            editor.DatabaseName = "beta";
            schema.Pending.SetResult(new[] { Column("stale_alpha_column") });
            await Task.Delay(100);
            Check(Popup() is null, "Database changes must suppress stale metadata results.");
            await Show("SELECT * FROM |");
            Check(Items().Select(c => c.Text).SequenceEqual(new[] { "beta_only" }), "Changed database binding must refresh candidates.");

            editor.DatabaseName = "alpha";
            schema.Reset();
            await Show("SELECT x.| FROM public.late x");
            await WaitFor(()=>schema.Calls==1);
            textEditor.TextArea.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            schema.Pending.SetResult(new[] { Column("late_id") });
            await Task.Delay(100);
            Check(Popup() is null, "Escape must suppress a pending completion popup.");
            schema.Reset();
            await Show("SELECT x.| FROM public.late x");
            await WaitFor(()=>schema.Calls==1);
            schema.Pending.SetResult(new[] { Column("fresh_id") });
            await WaitFor(()=>Items().Any(c=>c.Text=="fresh_id"));
            Check(Items().All(c=>c.Text!="late_id"),"Canceled metadata must not populate a later completion.");
            Popup()?.Close();

            // Exercise the actual settings window and editor TextInput / Ctrl+Space.
            var second=new SqlEditor{ObjectTreeRoots=new[]{root},ConnectionName=connection.Name,DatabaseName="alpha"};
            var secondWindow=new Window{Content=second,Width=500,Height=300};
            secondWindow.Show();
            await Task.Delay(50);
            try
            {
                async Task SetMode(string mode,bool read)
                {
                    var settings=new global::DatabaseManager.Avalonia.Views.SettingsWindow(settingsService);
                    settings.Show();await Task.Delay(50);
                    var combo=settings.FindControl<ComboBox>("CmbSqlCompletion")!;
                    combo.SelectedItem=combo.Items.OfType<ComboBoxItem>().Single(x=>Equals(x.Tag,mode));
                    settings.FindControl<CheckBox>("ChkSqlCompletionMetadata")!.IsChecked=read;
                    settings.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"保存"))
                        .RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Check(settings.Saved,"Real settings save.");
                    var restored=new DefaultAppSettingsService(settingsPath).Settings;
                    Check(restored.SqlCompletionMode==mode&&restored.SqlCompletionReadMetadata==read,"Persistent completion mode.");
                }
                void TypeAt(string sql,string input)
                {
                    int caret=sql.IndexOf('|');editor.SqlText=sql.Remove(caret,1);
                    textEditor.CaretOffset=caret;textEditor.Focus();
                    textEditor.TextArea.RaiseEvent(new TextInputEventArgs{RoutedEvent=InputElement.TextInputEvent,Text=input});
                }

                schema.Reset();
                await SetMode(SqlCompletionModes.Manual,true);
                TypeAt("SELECT x| FROM public.settings_lazy x",".");
                await Task.Delay(100);
                Check(Popup() is null&&schema.Calls==0&&schema.ObjectCalls==0,"Manual mode must not read on ordinary input.");
                KeyPress(Key.Space);await WaitFor(()=>schema.Calls==1);
                var pending=schema.Pending;
                await SetMode(SqlCompletionModes.Disabled,true);
                pending.SetResult(new[]{Column("stale_setting")});
                await Task.Delay(100);
                KeyPress(Key.Space);await Task.Delay(50);
                Check(Popup() is null&&schema.Calls==1,"Disabled mode must reject manual and delayed metadata.");
                var secondText=second.FindControl<TextEditor>("PART_TextEditor")!;
                second.SqlText="SEL";secondText.CaretOffset=3;
                secondText.TextArea.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Space,KeyModifiers=KeyModifiers.Control});
                Check(typeof(SqlEditor).GetField("_completionWindow",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(second) is null,"Settings affect other open tabs.");
                schema.Reset();
                await SetMode(SqlCompletionModes.Automatic,false);
                await Show("SELECT u.| FROM public.users u");
                Check(Items().Any(c=>c.Text=="name"),"Loaded fields remain available with metadata disabled.");
                await Show("SELECT x.| FROM public.settings_lazy x");
                Check(schema.Calls==0&&schema.ObjectCalls==0,"Disabling background metadata also suppresses manual network requests.");
                await SetMode(SqlCompletionModes.Automatic,true);
                TypeAt("SELECT x| FROM public.settings_lazy x",".");
                await WaitFor(()=>schema.Calls==1);
                schema.Pending.SetResult(new[]{Column("enabled_field")});
                await WaitFor(()=>Items().Any(c=>c.Text=="enabled_field"));
                schema.Reset();
                second.SqlText="SELECT x. FROM public.lazy x";
                secondText.CaretOffset="SELECT x.".Length;
                secondText.TextArea.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Space,KeyModifiers=KeyModifiers.Control});
                await WaitFor(()=>schema.Calls==1);
                var closingRead=schema.Pending;
                secondWindow.Close();
                closingRead.SetResult(new[]{Column("closed_tab_field")});
                await Task.Delay(100);
                Check(typeof(SqlEditor).GetField("_completionWindow",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(second) is null,"Closing a tab invalidates its pending metadata.");

            }
            finally{if(secondWindow.IsVisible)secondWindow.Close();}
            Console.WriteLine("Completion modes, persistent settings, cross-editor invalidation, keyboard trigger and late provider passed.");

            CompletionWindow? Popup() => (CompletionWindow?)typeof(SqlEditor).GetField("_completionWindow", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor);
            ICompletionData[] Items() => Popup()?.CompletionList.CompletionData.ToArray() ?? Array.Empty<ICompletionData>();
            async Task Show(string sql)
            {
                Popup()?.Close();
                int caret = sql.IndexOf('|');
                editor.SqlText = sql.Remove(caret, 1);
                textEditor.CaretOffset = caret;
                textEditor.Focus();
                textEditor.TextArea.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Space, KeyModifiers = KeyModifiers.Control });
                await Task.Delay(50);
            }
            void Accept(string name, string? content = null)
            {
                var popup = Popup() ?? throw new InvalidOperationException("Completion popup missing.");
                popup.CompletionList.SelectedItem = Items().Single(c => c.Text == name && (content is null || Equals(c.Content, content)));
                popup.CompletionList.RequestInsertion(new KeyEventArgs { Key = Key.Tab });
            }
        }
        finally
        {
            window.Close();
            servicesField.SetValue(app, originalServices);
        }

        void AddTable(string name, string database, bool loaded, string schemaName = "public",string[]? fields=null)
        {
            var table = new DbObjectTreeNode { Name = name, Schema = schemaName, DatabaseName = database,
                NodeType = DbObjectTreeNodeType.DbObject, DatabaseObjectType = DatabaseObjectType.Table,
                DbObject = new Table { Name = name, Schema = schemaName } };
            var columns = new DbObjectTreeNode { Name = "Columns", NodeType = DbObjectTreeNodeType.ChildFolder, IsLoaded = loaded };
            if (loaded) foreach (var column in fields??new[] { "id", "name", "order details" }) columns.AddChild(Column(column));
            table.AddChild(columns);
            connection.AddChild(table);
        }
    }

    private static DbObjectTreeNode Column(string name) => new() { Name = name, NodeType = DbObjectTreeNodeType.ChildObject, DatabaseObjectType = DatabaseObjectType.Column };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task WaitFor(Func<bool> predicate)
    {
        for (int i = 0; i < 100 && !predicate(); i++) await Task.Delay(25);
        Check(predicate(), "Timed out waiting for column completion.");
    }

    private sealed class CompletionSchema : IDbSchemaService
    {
        public TaskCompletionSource<IReadOnlyList<DbObjectTreeNode>> Pending { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public TaskCompletionSource<IReadOnlyList<DbObjectTreeNode>> ObjectPending { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ObjectCalls { get; private set; }
        public void Reset() { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously); Calls = 0; ObjectPending=new(TaskCreationOptions.RunContinuationsAsynchronously); ObjectCalls=0; }
        public Task<IReadOnlyList<DbObjectTreeNode>> GetCompletionObjectsAsync(ConnectionItem expected,string database,string? schema,string? name,CancellationToken ct=default)
        {
            if(name!="unexpanded") return Task.FromResult<IReadOnlyList<DbObjectTreeNode>>(Array.Empty<DbObjectTreeNode>());
            Check(database=="alpha" && schema=="public","Exact object request must use the query target.");
            ObjectCalls++; return ObjectPending.Task;
        }
        public Task<IReadOnlyList<DbObjectTreeNode>> GetTableChildNodesAsync(string c, string db, DbObjectChildType kind, DatabaseObject table, bool view = false, CancellationToken ct = default)
        { Calls++; return Pending.Task; }
        public IReadOnlyList<string> GetSupportedDatabaseTypes() => new[] { "Postgres" };
        public Task<IReadOnlyList<DbObjectTreeNode>> GetPrincipalNodesAsync(string c, DbPrincipalKind kind, string? db, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DbObjectTreeNode>> GetCatalogNodesAsync(string c, DbCatalogKind kind, string? db, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DbObjectTreeNode>> GetObjectTreeAsync(string c, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DbObjectTreeNode>> GetDatabaseChildrenAsync(string c, string db, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DbObjectTreeNode>> GetDbObjectNodesAsync(string c, string db, DatabaseObjectType type, string? schema = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> HasMultipleSchemasAsync(string c, string db, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DbObjectTreeNode>> GetSchemasAsync(string c, string db, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SearchResultItem>> SearchMetadataAsync(string c, string keyword, int limit = 100, string? db = null, string? schema = null, Action<string>? onWarning = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

using System.Net;
using System.Text;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;
using DatabaseManager.AppCore.Templating;

namespace DatabaseManager.AppCore.Services;

public sealed class DictionaryOptions
{
    public string Title { get; set; } = "数据字典";
    public string Introduction { get; set; } = "";
    public string ObjectTemplate { get; set; } = TemplateCatalog.GetBuiltinContent("dictionary", "dictionary-object");
    public string ColumnTemplate { get; set; } = TemplateCatalog.GetBuiltinContent("dictionary", "dictionary-column");
    public List<string> Objects { get; set; } = new();
}
public sealed record DictionaryDocument(string Title, IReadOnlyList<string> Lines);
public static class DataDictionaryService
{
    public static async Task<DictionaryDocument> ReadAsync(ConnectionItem connection, DictionaryOptions options, CancellationToken ct)
    {
        var db = DbInterpreterHelper.GetDbInterpreter(ConnectionHelper.ParseDatabaseType(connection.DatabaseType), ConnectionHelper.ToConnectionInfo(connection), new DbInterpreterOption { ThrowExceptionWhenErrorOccurs = true });
        ct.ThrowIfCancellationRequested();
        var schema = await db.GetSchemaInfoAsync(new SchemaInfoFilter { DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.View | DatabaseObjectType.Column | DatabaseObjectType.ForeignKey, ColumnType = ColumnType.TableColumn | ColumnType.ViewColumn });
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => Build(connection.Database, schema, options, ct), ct).ConfigureAwait(false);
    }
    public static DictionaryDocument Build(string database, SchemaInfo schema, DictionaryOptions options, CancellationToken ct = default)
    {
        var lines = new List<string> { options.Title, "数据库：" + database, options.Introduction, "目录" };
        string Name(DatabaseObject obj) => string.IsNullOrEmpty(obj.Schema) ? obj.Name : obj.Schema + "." + obj.Name;
        ct.ThrowIfCancellationRequested();
        var selected = options.Objects.ToHashSet(StringComparer.Ordinal);
        var objects = schema.Tables.Cast<DatabaseObject>().Concat(schema.Views).Where(t => selected.Count == 0 || selected.Contains(Name(t))).OrderBy(Name).ToArray();
        if (!selected.IsSubsetOf(objects.Select(Name))) throw new ArgumentException("选择的文档对象已不存在。");
        lines.AddRange(objects.Select((t, i) => $"{i + 1}. {Name(t)}"));
        var columns = schema.TableColumns.ToLookup(c => ((string?)c.Schema, c.TableName));
        var keys = schema.TableForeignKeys.ToLookup(k => ((string?)k.Schema, k.TableName));
        foreach (var obj in objects)
        {
            ct.ThrowIfCancellationRequested();
            string comment = obj is Table t ? t.Comment : "视图";
            lines.Add(Expand(options.ObjectTemplate, new() { ["schema"] = obj.Schema ?? "", ["name"] = obj.Name, ["comment"] = comment ?? "" }));
            foreach (var c in columns[(obj.Schema, obj.Name)].OrderBy(c => c.Order))
            {
                ct.ThrowIfCancellationRequested();
                lines.Add(Expand(options.ColumnTemplate, new() { ["name"] = c.Name, ["type"] = c.DataType, ["nullable"] = c.IsNullable ? "是" : "否", ["default"] = c.DefaultValue ?? "", ["comment"] = c.Comment ?? "" }));
            }
            foreach (var fk in keys[(obj.Schema, obj.Name)])
                lines.Add($"外键 {fk.Name}：({string.Join(", ", fk.Columns.Select(c => c.ColumnName))}) → {fk.ReferencedSchema}.{fk.ReferencedTableName} ({string.Join(", ", fk.Columns.Select(c => c.ReferencedColumnName))})");
            lines.Add("");
        }
        return new(options.Title, lines);
    }
    private static string Expand(string template, Dictionary<string, string> values)
    {
        var manifest = new TemplateManifest
        {
            Version = TemplateContract.CurrentVersion,
            Engine = "simple",
            Content = template,
            Variables = values.Keys.Select(name => new TemplateVariable { Name = name, Sample = values[name] }).ToList(),
        };
        return new TemplateEngine().Expand(manifest, values);
    }

    public static string Preview(DictionaryDocument doc)
    {
        const int maxChars = 64 * 1024, maxLines = 1000;
        var preview = new StringBuilder();
        for (int i = 0; i < doc.Lines.Count; i++)
        {
            var line = doc.Lines[i];
            if (i >= maxLines || line.Length + (long)preview.Length + 1 > maxChars)
            {
                if (i < maxLines && preview.Length < maxChars)
                {
                    if (i != 0) preview.Append('\n');
                    int take = Math.Min(line.Length, maxChars - preview.Length);
                    if (take > 0 && char.IsHighSurrogate(line[take-1])) take--;
                    preview.Append(line, 0, take);
                }
                preview.Append("\n… 仅显示部分预览；导出仍包含全部内容。");
                break;
            }
            if (i != 0) preview.Append('\n');
            preview.Append(line);
        }
        return preview.ToString();
    }

    public static Task SaveAsync(DictionaryDocument doc, string path, CancellationToken ct, ITemplateStore? templateStore = null)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("请选择完整输出路径。");
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".pdf" or ".html")) throw new ArgumentException("输出格式请选择 .pdf 或 .html。");
        return WorkbenchFileOutput.PublishAsync(path, (temp, token) => Task.Run(() =>
        {
            if (extension == ".pdf")
            {
                using var stream = File.Create(temp);
                SimpleDocumentPdf.Write(stream, doc.Lines, token);
                return;
            }
            var template = templateStore?.Get("export", "dictionary-html")?.Content
                ?? TemplateCatalog.GetBuiltinContent("export", "dictionary-html");
            var body = new StringBuilder();
            foreach (var line in doc.Lines)
            {
                token.ThrowIfCancellationRequested();
                body.Append("<p>").Append(WebUtility.HtmlEncode(line)).Append("</p>");
            }
            var html = Expand(template, new() { ["title"] = WebUtility.HtmlEncode(doc.Title), ["body"] = body.ToString() });
            token.ThrowIfCancellationRequested();
            File.WriteAllText(temp, html);
        }, token), ct);
    }
}

// A text PDF with a standard CJK CID font. Only one page of wrapped text is retained.
public static class SimpleDocumentPdf
{
    public static byte[] Create(IEnumerable<string> source)
    {
        using var result = new MemoryStream();
        Write(result, source, CancellationToken.None);
        return result.ToArray();
    }

    internal static void Write(Stream result, IEnumerable<string> source, CancellationToken ct)
    {
        var offsets = new List<long> { 0, 0, 0, 0, 0 };
        void Put(string text) => result.Write(Encoding.ASCII.GetBytes(text));
        void Begin(int id)
        {
            if (id == offsets.Count) offsets.Add(result.Position);
            else offsets[id] = result.Position;
            Put($"{id} 0 obj\n");
        }
        void End() => Put("\nendobj\n");

        ct.ThrowIfCancellationRequested();
        Put("%PDF-1.4\n");
        Begin(1); Put("<< /Type /Catalog /Pages 2 0 R >>"); End();
        Begin(3); Put("<< /Type /Font /Subtype /Type0 /BaseFont /STSong-Light /Encoding /UniGB-UCS2-H /DescendantFonts [4 0 R] >>"); End();
        Begin(4); Put("<< /Type /Font /Subtype /CIDFontType0 /BaseFont /STSong-Light /CIDSystemInfo << /Registry (Adobe) /Ordering (GB1) /Supplement 4 >> /DW 1000 /W [1 95 500] >>"); End();

        var page = new List<string>(45);
        void FlushPage()
        {
            ct.ThrowIfCancellationRequested();
            int id = offsets.Count;
            Begin(id); Put($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {id+1} 0 R >>"); End();
            string commands = "BT /F1 10 Tf 16 TL 40 802 Td\n"
                + string.Join("\n", page.Select(l => "<" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(l)) + "> Tj T*")) + "\nET";
            Begin(id+1); Put($"<< /Length {commands.Length} >>\nstream\n{commands}\nendstream"); End();
            page.Clear();
        }
        void Line(StringBuilder line)
        {
            page.Add(line.ToString()); line.Clear();
            if (page.Count == 45) FlushPage();
        }
        foreach (var raw in source)
        {
            ct.ThrowIfCancellationRequested();
            var line = new StringBuilder(); int width = 0, steps = 0;
            foreach (var rune in (raw ?? "").EnumerateRunes())
            {
                if ((steps++ & 1023) == 0) ct.ThrowIfCancellationRequested();
                int size = rune.Value > 255 ? 2 : 1;
                if (width + size > 94 || rune.Value == '\n') { Line(line); width = 0; }
                if (rune.Value is '\n' or '\r') continue;
                line.Append(rune.ToString()); width += size;
            }
            Line(line);
        }
        if (page.Count > 0 || offsets.Count == 5) FlushPage();
        Begin(2); Put($"<< /Type /Pages /Count {(offsets.Count-5)/2} /Kids [");
        for (int i=5;i<offsets.Count;i+=2) { ct.ThrowIfCancellationRequested(); Put($"{i} 0 R "); }
        Put("] >>"); End();
        long xref=result.Position;
        Put($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) { ct.ThrowIfCancellationRequested(); Put(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture) + " 00000 n \n"); }
        Put($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }
}

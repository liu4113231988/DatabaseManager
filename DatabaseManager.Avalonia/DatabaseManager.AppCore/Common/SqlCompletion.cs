using System.Text.RegularExpressions;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Common;

public sealed record SqlCompletionLookup(string Database,string? Schema,string? Name);
public sealed record SqlCompletionTable(string Name, string? Schema, string? Database, string? Alias,
    IReadOnlyList<string>? OutputColumns = null);

public sealed record SqlCompletionContext(int StartOffset, int EndOffset, string Prefix,
    IReadOnlyList<string> Qualifiers, bool AfterDot, bool ExpectsTable, bool ExpectsColumn,
    IReadOnlyList<SqlCompletionTable> Tables, bool TriggerAtBoundary = false, bool IsUsing = false,
    IReadOnlyList<string>? CommonTableNames = null);

/// <summary>不执行 SQL 的补全上下文分析；只从当前语句的查询作用域解析物理表。</summary>
public static class SqlCompletion
{
    private static readonly Regex Tokens = new("""
        (?<line>--[^\r\n]*)|(?<block>/\*)|(?<literal>'(?:''|[^'])*(?:'|$)|\$(?<tag>[A-Za-z_][A-Za-z_0-9]*|)\$[\s\S]*?(?:\$\k<tag>\$|$))|(?<id>\[(?:\]\]|[^\]])*(?:\]|$)|"(?:""|[^"])*(?:"|$)|`(?:``|[^`])*(?:`|$)|[\p{L}_][\p{L}\p{N}_$#]*)|(?<number>\d+(?:\.\d+)?)|(?<symbol>\S)
        """, RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Clauses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "JOIN", "WHERE", "ON", "USING", "GROUP", "ORDER", "HAVING", "UPDATE",
        "INTO", "SET", "VALUES", "RETURNING", "LIMIT", "OFFSET", "UNION", "EXCEPT", "INTERSECT",
        "FETCH", "FOR", "WINDOW", "QUALIFY",
    };
    private static readonly HashSet<string> AliasStops = new(Clauses, StringComparer.OrdinalIgnoreCase)
    {
        "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "AS", "FETCH", "FOR", "WINDOW", "NATURAL",
        "LATERAL", "APPLY", "WITH", "PARTITION", "SAMPLE", "PIVOT", "UNPIVOT", "OPTION", "CONNECT", "START",
        "AND", "OR", "NOT", "IN", "IS", "LIKE", "BETWEEN", "CASE", "WHEN", "THEN", "ELSE", "END", "DISTINCT", "ALL", "TOP",
    };
    private sealed record Token(string Text, int Start, int End, int Depth, bool Identifier);

    private static bool SetOperator(string value) => value.Equals("UNION", StringComparison.OrdinalIgnoreCase)
        || value.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase) || value.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase);

    public static SqlCompletionContext? Analyze(string sql, int caret, DatabaseType databaseType = DatabaseType.Unknown)
    {
        if (caret < 0 || caret > sql.Length) throw new ArgumentOutOfRangeException(nameof(caret));
        // 先线性定位当前语句，避免为历史脚本的每个标记创建正则对象。
        var (statementStart, statementEnd) = StatementRange(sql, caret);
        var tokens = new List<Token>();
        int skippedUntil = 0, depth = 0;
        foreach (Match match in Tokens.Matches(sql, statementStart))
        {
            if (match.Index >= statementEnd) break;
            if (match.Index < skippedUntil) continue;
            int end = match.Index + match.Length;
            bool ignored = match.Groups["line"].Success || match.Groups["literal"].Success || match.Groups["block"].Success;
            if (match.Groups["block"].Success)
            {
                int nesting = 1;
                while (end < sql.Length && nesting > 0)
                {
                    if (end + 1 < sql.Length && sql[end] == '/' && sql[end + 1] == '*') { nesting++; end += 2; }
                    else if (end + 1 < sql.Length && sql[end] == '*' && sql[end + 1] == '/') { nesting--; end += 2; }
                    else end++;
                }
                skippedUntil = end;
            }
            if (ignored)
            {
                if (caret > match.Index && caret <= end) return null;
                continue;
            }
            if (match.Value == ")") depth = Math.Max(0, depth - 1);
            tokens.Add(new(match.Value, match.Index, end, depth, match.Groups["id"].Success));
            if (match.Value == "(") depth++;
        }

        var word = tokens.FirstOrDefault(t => t.Identifier && t.Start < caret && caret <= t.End);
        int start = word?.Start ?? caret, finish = word?.End ?? caret;
        string prefix = word is null ? string.Empty : Unquote(sql[start..caret]);
        if (start > 0 && sql[start - 1] is '@' or ':') return null;
        int before = tokens.FindLastIndex(t => t.End <= start);
        bool afterDot = before >= 0 && tokens[before].Text == ".";
        var qualifiers = new List<string>();
        int previous = before;
        if (afterDot)
        {
            previous--;
            while (previous >= 0 && tokens[previous].Identifier)
            {
                qualifiers.Insert(0, tokens[previous--].Text);
                if (previous < 0 || tokens[previous].Text != ".") break;
                previous--;
            }
        }
        bool expectsTable = previous >= 0 && tokens[previous].Text.ToUpperInvariant() is "FROM" or "JOIN" or "UPDATE" or "INTO" or "TABLE";

        var queries = new Stack<Token>();
        foreach (var token in tokens.TakeWhile(t => t.Start < caret))
        {
            if (token.Text == ")")
                while (queries.TryPeek(out var query) && query.Depth > token.Depth) queries.Pop();
            if (token.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase) || SetOperator(token.Text))
            {
                while (queries.TryPeek(out var query) && query.Depth >= token.Depth) queries.Pop();
                if (token.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase)) queries.Push(token);
            }
        }
        queries.TryPeek(out var select);
        int scopeDepth = select?.Depth ?? 0;
        int scopeStart = select?.Start ?? statementStart;
        scopeStart = Math.Max(scopeStart, tokens.LastOrDefault(t => t.Depth == scopeDepth && t.End <= caret
            && SetOperator(t.Text))?.End ?? 0);
        int scopeEnd = tokens.FirstOrDefault(t => t.Start >= caret && (t.Depth < scopeDepth
            || (t.Start > scopeStart && t.Depth == scopeDepth && SetOperator(t.Text))))?.Start ?? statementEnd;
        var scope = tokens.Where(t => t.Start >= scopeStart && t.Start < scopeEnd && t.Depth == scopeDepth).ToList();
        var clause = scope.LastOrDefault(t => t.End <= start && Clauses.Contains(t.Text))?.Text.ToUpperInvariant();
        bool usingColumns = clause == "USING";
        bool expectsColumn = clause is "SELECT" or "WHERE" or "ON" or "GROUP" or "ORDER" or "HAVING" or "SET" or "RETURNING" or "USING" or "QUALIFY";
        bool inFromAtCaret = false;
        foreach (var token in scope.Where(t=>t.End<=start))
        {
            if (token.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase) || token.Text.Equals("JOIN", StringComparison.OrdinalIgnoreCase)) inFromAtCaret = true;
            else if (Clauses.Contains(token.Text) && token.Text.ToUpperInvariant() is not ("ON" or "USING")) inFromAtCaret = false;
        }
        if (before >= 0 && tokens[before].Text == "," && tokens[before].Depth==scopeDepth && inFromAtCaret) expectsTable = true;
        if (expectsTable) expectsColumn = false;
        string previousText = before >= 0 ? tokens[before].Text.ToUpperInvariant() : "";
        bool autoBoundary = (expectsTable || expectsColumn) && previousText is "SELECT" or "FROM" or "JOIN" or "UPDATE" or "INTO"
            or "WHERE" or "ON" or "BY" or "HAVING" or "SET" or "RETURNING" or "AND" or "OR" or "NOT" or "WHEN" or "THEN"
            or "ELSE" or "DISTINCT" or "ALL" or "," or "(" or "=" or "<" or ">" or "+" or "-" or "*" or "/";

        var ctes = new List<(string Name, IReadOnlyList<string> Columns)>();
        // Only syntactically explicit names are inferred. Wildcards and unnamed
        // expressions stay unknown; the reference still shadows physical tables.
        int ClosingParen(int open)
        {
            if (open < 0 || open >= tokens.Count || tokens[open].Text != "(") return -1;
            for (int j = open + 1; j < tokens.Count; j++)
                if (tokens[j].Depth == tokens[open].Depth && tokens[j].Text == ")") return j;
            return -1;
        }

        IReadOnlyList<string> ProjectedColumns(int open, int close)
        {
            if (close < 0) return Array.Empty<string>();
            int depth = tokens[open].Depth + 1;
            var projection = tokens.Skip(open + 1).Take(close - open - 1).Where(t => t.Depth == depth).ToArray();
            int selectIndex = Array.FindIndex(projection, t => t.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase));
            if (selectIndex < 0) return Array.Empty<string>();
            var result = new List<string>();
            var segment = new List<Token>();
            void AddSegment()
            {
                if (segment.Count >= 2 && segment[^2].Text.Equals("AS", StringComparison.OrdinalIgnoreCase) && segment[^1].Identifier
                    && !AliasStops.Contains(segment[^1].Text)) result.Add(segment[^1].Text);
                else if (segment.Count > 0 && segment.Count % 2 == 1
                    && segment.Select((t, i) => i % 2 == 0 ? t.Identifier && !AliasStops.Contains(t.Text) : t.Text == ".").All(x => x))
                    result.Add(segment[^1].Text);
                segment.Clear();
            }
            for (int j = selectIndex+1; j < projection.Length; j++)
            {
                var t = projection[j];
                if (Clauses.Contains(t.Text)) break;
                if (segment.Count == 0 && j == selectIndex+1 && t.Text.ToUpperInvariant() is "DISTINCT" or "ALL") continue;
                if (t.Text == ",") AddSegment(); else segment.Add(t);
            }
            AddSegment();
            // Duplicate projection names are ambiguous and must not become
            // silently "unique" field completions.
            var comparer=databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle or DatabaseType.DM
                ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var counts=new Dictionary<string,int>(comparer);
            foreach(var value in result)
            {
                var key=NormalizeIdentifier(value,databaseType);
                counts[key]=counts.GetValueOrDefault(key)+1;
            }
            return result.Where(x=>counts[NormalizeIdentifier(x,databaseType)]==1).ToArray();
        }
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Text.Equals("WITH", StringComparison.OrdinalIgnoreCase)) continue;
            int cteDepth = tokens[i].Depth;
            if (cteDepth > scopeDepth || tokens[i].Start > scopeStart
                || tokens.Skip(i+1).Any(t=>t.Start<scopeStart && t.Depth<cteDepth)) continue;
            int next=i+1;
            if (next<tokens.Count && tokens[next].Text.Equals("RECURSIVE",StringComparison.OrdinalIgnoreCase)) next++;
            while (next<tokens.Count && tokens[next].Depth==cteDepth && tokens[next].Identifier)
            {
                var name=tokens[next++].Text;
                IReadOnlyList<string>? explicitColumns=null;
                if (next<tokens.Count && tokens[next].Text=="(")
                {
                    int close=ClosingParen(next);
                    if(close<0)break;
                    var items=tokens.Skip(next+1).Take(close-next-1).ToArray();
                    if(items.Length>0 && items.Length%2==1 && items.Select((t,j)=>j%2==0?t.Identifier:t.Text==",").All(x=>x))
                        explicitColumns=items.Where((_,j)=>j%2==0).Select(t=>t.Text).ToArray();
                    next=close+1;
                }
                if(next>=tokens.Count || !tokens[next].Text.Equals("AS",StringComparison.OrdinalIgnoreCase))break;
                next++;
                if(next<tokens.Count && tokens[next].Text.Equals("NOT",StringComparison.OrdinalIgnoreCase))next++;
                if(next<tokens.Count && tokens[next].Text.Equals("MATERIALIZED",StringComparison.OrdinalIgnoreCase))next++;
                int end=ClosingParen(next);
                if(end<0)break;
                ctes.Add((name,explicitColumns??ProjectedColumns(next,end)));
                next=end+1;
                if(next>=tokens.Count || tokens[next].Text!=",")break;
                next++;
            }
        }
        var tables = new List<SqlCompletionTable>();
        bool inFrom = false;
        for (int i = 0; i < scope.Count - 1; i++)
        {
            string keyword = scope[i].Text.ToUpperInvariant();
            if (keyword is "FROM" or "JOIN") inFrom = true;
            else if (Clauses.Contains(keyword) && keyword is not ("ON" or "USING")) inFrom=false;
            if (keyword is not ("FROM" or "JOIN" or "UPDATE" or "INTO") && !(keyword == "," && inFrom)) continue;
            int next = i + 1;
            var parts = new List<string>();
            IReadOnlyList<string>? projected = null;
            if (scope[next].Text.Equals("LATERAL",StringComparison.OrdinalIgnoreCase)) next++;
            if(next>=scope.Count)continue;
            if (scope[next].Text == "(")
            {
                var opening=scope[next];
                int index=tokens.FindIndex(t=>t.Start==opening.Start);
                int close=ClosingParen(index);
                if(close>=0) projected=ProjectedColumns(index,close);
                while (next < scope.Count && scope[next].Text != ")") next++;
                next++;
            }
            else
            {
                while (next < scope.Count && scope[next].Identifier && !AliasStops.Contains(scope[next].Text))
                {
                    parts.Add(scope[next++].Text);
                    if (next >= scope.Count || scope[next].Text != ".") break;
                    next++;
                }
            }
            if (next < scope.Count && scope[next].Text.Equals("AS", StringComparison.OrdinalIgnoreCase)) next++;
            string? alias = next < scope.Count && scope[next].Identifier && !AliasStops.Contains(scope[next].Text) ? scope[next].Text : null;
            if (parts.Count > 3) continue;
            var cte = parts.Count == 1 ? ctes.LastOrDefault(c=>AliasEquals(c.Name,parts[0],databaseType)) : default;
            // Table-valued calls must shadow a physical table of the same name;
            // parameters and returned shape are not inferable here.
            bool tableFunction = parts.Count>0 && next<scope.Count && scope[next].Text=="(";
            if(tableFunction)
            {
                while(next<scope.Count && scope[next].Text!=")")next++;
                next++;
                if(next<scope.Count && scope[next].Text.Equals("AS",StringComparison.OrdinalIgnoreCase))next++;
                alias=next<scope.Count && scope[next].Identifier && !AliasStops.Contains(scope[next].Text)?scope[next].Text:null;
                projected=Array.Empty<string>();
            }
            bool logical = cte.Name is not null || parts.Count==0 || tableFunction;
            tables.Add(new(logical ? string.Empty : parts.LastOrDefault() ?? string.Empty,
                parts.Count >= 2 ? parts[^2] : null, parts.Count == 3 ? parts[0] : null,
                alias ?? (logical ? parts.LastOrDefault() : null), cte.Columns??projected));
        }
        return new(start, finish, prefix, qualifiers, afterDot, expectsTable, expectsColumn, tables, autoBoundary, usingColumns,ctes.Select(c=>c.Name).Distinct(StringComparer.Ordinal).ToArray());
    }

    private static (int Start, int End) StatementRange(string sql, int caret)
    {
        int start = 0;
        for (int i = 0; i < sql.Length;)
        {
            char c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] is not ('\r' or '\n')) i++;
                continue;
            }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int nesting = 1;
                i += 2;
                while (i < sql.Length && nesting > 0)
                {
                    if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*') { nesting++; i += 2; }
                    else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/') { nesting--; i += 2; }
                    else i++;
                }
                continue;
            }
            if (c is '\'' or '"' or '[' or '`')
            {
                char close = c == '[' ? ']' : c;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i++] != close) continue;
                    if (i < sql.Length && sql[i] == close) { i++; continue; }
                    break;
                }
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                do { i++; } while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' or '#'));
                continue;
            }
            if (c == '$')
            {
                int tagEnd = i + 1;
                while (tagEnd < sql.Length && (char.IsAsciiLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_')) tagEnd++;
                if (tagEnd < sql.Length && sql[tagEnd] == '$'
                    && (tagEnd == i + 1 || char.IsAsciiLetter(sql[i + 1]) || sql[i + 1] == '_'))
                {
                    var tag = sql[i..(tagEnd + 1)];
                    int end = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                    i = end < 0 ? sql.Length : end + tag.Length;
                    continue;
                }
            }
            if (c == ';')
            {
                if (i >= caret) return (start, i);
                start = i + 1;
            }
            i++;
        }
        return (start, sql.Length);
    }

    public static IEnumerable<DbObjectTreeNode> Objects(IEnumerable<DbObjectTreeNode>? roots, string connectionName, string? databaseName)
    {
        if (roots is null || string.IsNullOrWhiteSpace(connectionName)) return Enumerable.Empty<DbObjectTreeNode>();
        var connection = Connection(roots, connectionName);
        if (connection is null) return Enumerable.Empty<DbObjectTreeNode>();
        string? database = string.IsNullOrWhiteSpace(databaseName) ? connection.Connection?.Database : databaseName;
        var comparison = connection.Connection?.DatabaseType is DatabaseTypeNames.Postgres or DatabaseTypeNames.KingbaseES ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return Descendants(connection).Where(n => n.NodeType == DbObjectTreeNodeType.DbObject && !n.IsPlaceholder
            && (string.IsNullOrWhiteSpace(database) || string.Equals(n.DatabaseName, database, comparison)));
    }

    public static DbObjectTreeNode? Connection(IEnumerable<DbObjectTreeNode>? roots, string connectionName)
        => roots?.SelectMany(root => new[] { root }.Concat(root.Children))
            .FirstOrDefault(n => n.NodeType == DbObjectTreeNodeType.Connection && n.Name.Equals(connectionName, StringComparison.OrdinalIgnoreCase));

    public static DbObjectTreeNode? ResolveTable(IEnumerable<DbObjectTreeNode>? roots, string connection, string? database,
        SqlCompletionTable table, SqlCompletionCatalog? catalog = null)
    {
        if (string.IsNullOrEmpty(table.Name)) return null;
        if (catalog is not null)
        {
            Enum.TryParse<DatabaseType>(catalog.Connection.Connection?.DatabaseType, true, out var cachedDatabaseType);
            return catalog.ResolveTable(database, table, cachedDatabaseType);
        }
        Enum.TryParse<DatabaseType>(Connection(roots, connection)?.Connection?.DatabaseType, true, out var databaseType);
        string? targetDatabase = table.Database is null ? database : Unquote(table.Database);
        string? schema = table.Schema;
        if (databaseType == DatabaseType.MySql && schema is not null)
        {
            if (table.Database is not null) return null;
            targetDatabase = Unquote(schema);
            schema = null;
        }
        if (table.Database is not null && databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES)
        {
            var current = string.IsNullOrWhiteSpace(database) ? Connection(roots, connection)?.Connection?.Database : database;
            if (!string.Equals(current, targetDatabase, StringComparison.Ordinal)) return null;
        }
        var matches = Objects(roots, connection, targetDatabase)
            .Where(n => n.DatabaseObjectType is DatabaseObjectType.Table or DatabaseObjectType.View)
            .Where(n => IdentifierEquals(n.Name, table.Name, databaseType) && (schema is null || IdentifierEquals(n.Schema, schema, databaseType)))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public static DbObjectTreeNode? TableAtDot(IEnumerable<DbObjectTreeNode>? roots, string connection, string? database,
        SqlCompletionContext context, SqlCompletionCatalog? catalog = null)
    {
        if (catalog is not null)
        {
            Enum.TryParse<DatabaseType>(catalog.Connection.Connection?.DatabaseType, true, out var cachedDatabaseType);
            return catalog.TableAtDot(database, context, cachedDatabaseType);
        }
        var parts = context.Qualifiers;
        if (!context.AfterDot || parts.Count is 0 or > 3 || context.ExpectsTable) return null;
        if (parts.Count == 1)
        {
            Enum.TryParse<DatabaseType>(Connection(roots, connection)?.Connection?.DatabaseType, true, out var databaseType);
            var reference = context.Tables.Where(t => AliasEquals(t.Alias ?? t.Name, parts[0], databaseType)).ToArray();
            if (reference.Length > 0) return reference.Length == 1 ? ResolveTable(roots, connection, database, reference[0]) : null;
            if (context.Tables.Count > 0) return null;
        }
        return ResolveTable(roots, connection, database, new(parts[^1], parts.Count >= 2 ? parts[^2] : null, parts.Count == 3 ? parts[0] : null, null));
    }

    /// <summary>Exact metadata identity; a qualifier is a database in MySQL, not a schema.
    /// Only the current configured file/PG database can be loaded via a separate metadata connection.</summary>
    public static SqlCompletionLookup? Lookup(string? currentDatabase, string? defaultDatabase, DatabaseType databaseType, SqlCompletionTable table)
    {
        if (string.IsNullOrEmpty(table.Name)) return null;
        string? database=string.IsNullOrWhiteSpace(currentDatabase)?defaultDatabase:currentDatabase;
        string? schema=table.Schema is null?null:NormalizeIdentifier(table.Schema,databaseType);
        if(table.Database is not null) database=NormalizeIdentifier(table.Database,databaseType);
        if(databaseType==DatabaseType.MySql && schema is not null)
        {
            if(table.Database is not null)return null;
            database=schema;schema=null;
        }
        if(databaseType is DatabaseType.Sqlite or DatabaseType.DuckDB)
        {
            if(table.Database is not null)return null;
            if(databaseType==DatabaseType.Sqlite && schema is not null)
            {
                if(!schema.Equals("main",StringComparison.OrdinalIgnoreCase))return null;
                schema=null;
            }
        }
        if(databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES &&
            !string.Equals(database,string.IsNullOrWhiteSpace(currentDatabase)?defaultDatabase:currentDatabase,StringComparison.Ordinal))return null;
        return string.IsNullOrWhiteSpace(database)?null:new(database,schema,NormalizeIdentifier(table.Name,databaseType));
    }

    public static string Unquote(string value)
    {
        if (value.Length == 0 || value[0] is not ('[' or '"' or '`')) return value;
        char close = value[0] == '[' ? ']' : value[0];
        var body = value[1..];
        if (body.EndsWith(close)) body = body[..^1];
        return body.Replace(new string(close, 2), close.ToString(), StringComparison.Ordinal);
    }

    public static bool IdentifierEquals(string? value, string identifier, DatabaseType databaseType = DatabaseType.Unknown)
    {
        if (IsQuoted(identifier)) return string.Equals(value, Unquote(identifier), StringComparison.Ordinal);
        return databaseType switch
        {
            DatabaseType.Postgres or DatabaseType.KingbaseES => string.Equals(value, identifier.ToLowerInvariant(), StringComparison.Ordinal),
            DatabaseType.Oracle or DatabaseType.DM => string.Equals(value, identifier.ToUpperInvariant(), StringComparison.Ordinal),
            _ => string.Equals(value, identifier, StringComparison.OrdinalIgnoreCase),
        };
    }

    public static string NormalizeIdentifier(string declared, DatabaseType databaseType)
    {
        string name = Unquote(declared);
        return IsQuoted(declared) ? name : databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES ? name.ToLowerInvariant()
            : databaseType is DatabaseType.Oracle or DatabaseType.DM ? name.ToUpperInvariant() : name;
    }

    public static bool AliasEquals(string declared, string identifier, DatabaseType databaseType)
        => IdentifierEquals(NormalizeIdentifier(declared,databaseType), identifier, databaseType);

    private static bool IsQuoted(string value) => value.Length > 0 && value[0] is '[' or '"' or '`';

    private static IEnumerable<DbObjectTreeNode> Descendants(DbObjectTreeNode node)
    {
        foreach (var child in node.Children)
        {
            yield return child;
            if (child.Children.Count == 0) continue;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}

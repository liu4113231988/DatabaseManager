using System.Text.RegularExpressions;
using DatabaseInterpreter.Model;
using DatabaseManager.AppCore.Models;

namespace DatabaseManager.AppCore.Common;

public sealed record SqlCompletionLookup(string Database,string? Schema,string? Name);
public sealed record SqlCompletionTable(string Name, string? Schema, string? Database, string? Alias,
    IReadOnlyList<string>? OutputColumns = null, SqlCompletionTable? WildcardSource = null,
    IReadOnlyList<SqlCompletionProjectionPart>? ProjectionParts = null, bool CompleteOutput = false);

/// <summary>One ordered projection segment: an explicitly named expression or a wildcard over confirmed sources.
/// UsingNames describes a single validated two-source USING merge, never an arbitrary join tree.</summary>
public sealed record SqlCompletionProjectionPart(string? Name, IReadOnlyList<SqlCompletionTable>? Sources = null,
    IReadOnlyList<string>? UsingNames = null);

public sealed record SqlCompletionContext(int StartOffset, int EndOffset, string Prefix,
    IReadOnlyList<string> Qualifiers, bool AfterDot, bool ExpectsTable, bool ExpectsColumn,
    IReadOnlyList<SqlCompletionTable> Tables, bool TriggerAtBoundary = false, bool IsUsing = false,
    IReadOnlyList<string>? CommonTableNames = null,
    IReadOnlyList<IReadOnlyList<SqlCompletionTable>>? OuterScopes = null,
    IReadOnlyList<string>? OrderOutputNames = null,
    IReadOnlyList<string>? UsedUsingColumns = null,
    bool RestrictUnboundQualifier = false, SqlCompletionTable? OrderProjection = null,
    bool TargetColumnsOnly = false, IReadOnlyList<string>? UsedTargetColumns = null,
    SqlPredicateHint PredicateHint = SqlPredicateHint.None, bool QuotedPrefix = false,
    bool CanSuggestFunctions = false, string? ActiveFunction = null, int ActiveArgument = 0);

/// <summary>不执行 SQL 的补全上下文分析；只从当前语句的查询作用域解析物理表。</summary>
public static partial class SqlCompletion
{
    private static readonly Regex Tokens = new("""
        (?<line>--[^\r\n]*)|(?<block>/\*)|(?<literal>'(?:''|[^'])*(?:'|$)|\$(?<tag>[A-Za-z_][A-Za-z_0-9]*|)\$[\s\S]*?(?:\$\k<tag>\$|$))|(?<id>\[(?:\]\]|[^\]])*(?:\]|$)|"(?:""|[^"])*(?:"|$)|`(?:``|[^`])*(?:`|$)|[\p{L}_][\p{L}\p{N}_$#]*)|(?<number>\d+(?:\.\d+)?)|(?<symbol>\S)
        """, RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Clauses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "JOIN", "APPLY", "WHERE", "ON", "USING", "GROUP", "ORDER", "HAVING", "UPDATE",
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
    private sealed record Projection(IReadOnlyList<string> Names, SqlCompletionTable? WildcardSource = null,
        IReadOnlyList<SqlCompletionProjectionPart>? Parts = null, bool Complete = false, int? Width = null)
    {
        public SqlCompletionTable ToReference()=>new(string.Empty,null,null,null,Names,WildcardSource,Parts,Complete);
    }
    private sealed record Cte(string Name, Projection Shape);
    private static readonly Projection UnknownProjection = new(Array.Empty<string>());

    private static bool SetOperator(string value) => value.Equals("UNION", StringComparison.OrdinalIgnoreCase)
        || value.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase) || value.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase);

    private static List<Token>? ReadStatementTokens(string sql,int caret,int statementStart,int statementEnd,bool allowLiteralCaret=false)
    {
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
                if (caret > match.Index && caret <= end && !(allowLiteralCaret&&match.Groups["literal"].Success)) return null;
                // Preserve expression shape without exposing literal contents.
                if (match.Groups["literal"].Success) tokens.Add(new("<literal>",match.Index,end,depth,false));
                continue;
            }
            if (match.Value == ")") depth = Math.Max(0, depth - 1);
            tokens.Add(new(match.Value, match.Index, end, depth, match.Groups["id"].Success));
            if (match.Value == "(") depth++;
        }

        return tokens;
    }

    // Signature help is independent of field discovery and does not need to
    // parse the sources after the caret. Literal contents remain opaque.
    public static SqlFunctionHelp? AnalyzeFunctionHelp(string sql,int caret,DatabaseType type)
    {
        if(caret<=0||caret>sql.Length||sql.LastIndexOf('(',caret-1)<0)return null;
        var (statementStart,_)=StatementRange(sql,caret);
        var tokens=ReadStatementTokens(sql,caret,statementStart,caret,allowLiteralCaret:true);
        return tokens is null?null:FindFunctionHelp(tokens,caret,type);
    }

    private static SqlFunctionHelp? FindFunctionHelp(List<Token> tokens,int caret,DatabaseType type)
    {
        var opens=new Stack<int>();
        for(int i=0;i<tokens.Count&&tokens[i].Start<caret;i++)
        {
            if(tokens[i].Text=="(")opens.Push(i);
            else if(tokens[i].Text==")"&&opens.Count>0)opens.Pop();
        }
        // The nearest callable context wins; do not expose an outer
        // signature while inside an unknown inner routine or subquery.
        foreach(int open in opens.Take(16))
        {
            int depth=tokens[open].Depth+1;
            if(tokens.Skip(open+1).TakeWhile(t=>t.Start<caret).Any(t=>t.Depth==depth&&t.Text.Equals("SELECT",StringComparison.OrdinalIgnoreCase)))return null;
            if(open==0||!tokens[open-1].Identifier)continue;
            if(open>=2&&tokens[open-2].Text.ToUpperInvariant() is ("INTO" or "AS" or "FUNCTION" or "PROCEDURE" or "TABLE"))return null;
            var name=tokens[open-1].Text;
            if(IsQuoted(name))return null;
            var function=SqlCompletionFunctions.Find(type,name);
            if(function is null)
            {
                if(AliasStops.Contains(name)||name.ToUpperInvariant() is "EXISTS" or "OVER" or "FILTER" or "WITHIN")continue;
                return null; // unknown user routine/signature
            }
            if(open>=2&&tokens[open-2].Text==".")
            {
                if(type is not (DatabaseType.Postgres or DatabaseType.KingbaseES)||open<3||
                    !AliasEquals(tokens[open-3].Text,"pg_catalog",type))return null;
                if(open>=4&&tokens[open-4].Text==".")return null;
            }
            int argument=tokens.Skip(open+1).TakeWhile(t=>t.Start<caret).Count(t=>t.Depth==depth&&
                (t.Text==","||function.Name=="CAST"&&t.Text.Equals("AS",StringComparison.OrdinalIgnoreCase)));
            return new(function,argument);
        }
        return null;
    }

    private static bool CompletedOperand(Token token)
        => token.Text is ")" or "<literal>"||char.IsDigit(token.Text[0])||
            token.Identifier&&!AliasStops.Contains(token.Text)&&token.Text.ToUpperInvariant() is not ("EXISTS" or "IS" or "NULLIF" or "LIKE" or "ILIKE" or "BETWEEN" or "IN" or "ESCAPE" or "COLLATE");

    private static SqlPredicateHint PredicateAt(List<Token> tokens,int before,int start,string? clause,bool afterDot,bool quoted)
    {
        if(before<0||afterDot||quoted||clause is not ("WHERE" or "ON" or "HAVING" or "QUALIFY"))return SqlPredicateHint.None;
        var previous=tokens[before];
        string text=previous.Text.ToUpperInvariant();
        if(text=="IS")return SqlPredicateHint.Is;
        if(text=="NOT"&&before>0)
        {
            if(tokens[before-1].Text.Equals("IS",StringComparison.OrdinalIgnoreCase))return SqlPredicateHint.IsNot;
            if(CompletedOperand(tokens[before-1]))return SqlPredicateHint.InfixNot;
        }
        if(previous.End>=start||!CompletedOperand(previous))return SqlPredicateHint.None;
        int expressionDepth=previous.Depth;
        bool separatorSeen=false;
        for(int j=before-1;j>=0;j--)
        {
            var t=tokens[j];
            if(t.Depth<expressionDepth)break;
            if(t.Depth!=expressionDepth)continue;
            var token=t.Text.ToUpperInvariant();
            if(token=="BETWEEN")return separatorSeen?SqlPredicateHint.AfterPredicate:SqlPredicateHint.BetweenSeparator;
            if(token=="AND"&&!separatorSeen){separatorSeen=true;continue;}
            if(token is "AND" or "OR" or "WHERE" or "ON" or "HAVING" or "QUALIFY" or "," or "(")break;
            // A comparison in an earlier AND term is not the current term.
            if(separatorSeen)continue;
            if(token is "LIKE" or "ILIKE")return SqlPredicateHint.AfterLike;
            if(token is "=" or "<" or ">" or "IS" or "IN" or "ESCAPE")return SqlPredicateHint.AfterPredicate;
        }
        return SqlPredicateHint.AfterOperand;
    }

    public static SqlCompletionContext? Analyze(string sql, int caret, DatabaseType databaseType = DatabaseType.Unknown)
    {
        if (caret < 0 || caret > sql.Length) throw new ArgumentOutOfRangeException(nameof(caret));
        // 先线性定位当前语句，避免为历史脚本的每个标记创建正则对象。
        var (statementStart, statementEnd) = StatementRange(sql, caret);
        var tokens=ReadStatementTokens(sql,caret,statementStart,statementEnd);
        if(tokens is null)return null;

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
        bool expectsTable = previous >= 0 && tokens[previous].Text.ToUpperInvariant() is "FROM" or "JOIN" or "APPLY" or "LATERAL" or "UPDATE" or "INTO" or "TABLE";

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
            if (token.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase) || token.Text.Equals("JOIN", StringComparison.OrdinalIgnoreCase) || token.Text.Equals("APPLY",StringComparison.OrdinalIgnoreCase)) inFromAtCaret = true;
            else if (Clauses.Contains(token.Text) && token.Text.ToUpperInvariant() is not ("ON" or "USING")) inFromAtCaret = false;
        }
        if (before >= 0 && tokens[before].Text == "," && tokens[before].Depth==scopeDepth && inFromAtCaret) expectsTable = true;
        if (expectsTable) expectsColumn = false;
        string previousText = before >= 0 ? tokens[before].Text.ToUpperInvariant() : "";
        bool autoBoundary = (expectsTable || expectsColumn) && previousText is "SELECT" or "FROM" or "JOIN" or "APPLY" or "LATERAL" or "UPDATE" or "INTO"
            or "WHERE" or "ON" or "BY" or "HAVING" or "SET" or "RETURNING" or "AND" or "OR" or "NOT" or "WHEN" or "THEN"
            or "ELSE" or "DISTINCT" or "ALL" or "IS" or "LIKE" or "ILIKE" or "IN" or "BETWEEN" or "," or "(" or "=" or "<" or ">" or "+" or "-" or "*" or "/";

        int ClosingParen(int open)
        {
            if(open<0 || open>=tokens.Count || tokens[open].Text!="(")return -1;
            for(int j=open+1;j<tokens.Count;j++)
                if(tokens[j].Depth==tokens[open].Depth && tokens[j].Text==")")return j;
            return -1;
        }

        IReadOnlyList<string> UniqueNames(IEnumerable<string> names)
        {
            var comparer=databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle or DatabaseType.DM
                ?StringComparer.Ordinal:StringComparer.OrdinalIgnoreCase;
            var values=names.ToArray();
            var counts=new Dictionary<string,int>(comparer);
            foreach(var value in values)
            {
                var key=NormalizeIdentifier(value,databaseType);
                counts[key]=counts.GetValueOrDefault(key)+1;
            }
            return values.Where(x=>counts[NormalizeIdentifier(x,databaseType)]==1).ToArray();
        }

        IReadOnlyList<string>? ExplicitColumnList(int open,int close)
        {
            if(close<=open)return null;
            var items=tokens.Skip(open+1).Take(close-open-1).ToArray();
            return items.Length>0 && items.Length%2==1 &&
                items.Select((t,j)=>j%2==0?t.Identifier&&!AliasStops.Contains(t.Text):t.Text==",").All(x=>x)
                ?items.Where((_,j)=>j%2==0).Select(t=>t.Text).ToArray():null;
        }

        List<Token> ScopeFor(Token query)
        {
            int end=tokens.FirstOrDefault(t=>t.Start>query.Start &&
                (t.Depth<query.Depth || t.Depth==query.Depth&&SetOperator(t.Text)))?.Start??statementEnd;
            return tokens.Where(t=>t.Start>=query.Start&&t.Start<end&&t.Depth==query.Depth).ToList();
        }

        // Projection names and wildcard segments keep their SQL order.
        // Unknown expression names make the shape partial; partial shapes may
        // still show known named columns directly but cannot be expanded by *.
        Projection ReadProjection(IReadOnlyList<Token> query,IReadOnlyList<Cte> visible,int nesting,bool onlyAliases=false)
        {
            int selectIndex=-1;
            for(int j=0;j<query.Count;j++)
                if(query[j].Text.Equals("SELECT",StringComparison.OrdinalIgnoreCase)){selectIndex=j;break;}
            if(selectIndex<0||nesting>=8)return UnknownProjection;
            var named=new List<string>();
            var aliases=new List<string>();
            var parts=new List<SqlCompletionProjectionPart>();
            var segment=new List<Token>();
            List<SqlCompletionTable>? sources=null;
            bool unknown=false,hasWildcard=false;
            int segments=0;
            string? ReadName()
            {
                if(segment.Count>=2&&segment[^2].Text.Equals("AS",StringComparison.OrdinalIgnoreCase)&&segment[^1].Identifier
                    && !AliasStops.Contains(segment[^1].Text))
                {aliases.Add(segment[^1].Text);return segment[^1].Text;}
                if(segment.Count>0&&segment.Count%2==1&&segment.Select((t,i)=>i%2==0?t.Identifier&&!AliasStops.Contains(t.Text):t.Text==".").All(x=>x))
                    return segment[^1].Text;
                return null;
            }
            bool CanExpand(SqlCompletionTable source)=>source.Name.Length>0||source.CompleteOutput;
            void AddSegment()
            {
                if(segment.Count==0){unknown=true;return;}
                segments++;
                bool bare=segment.Count==1&&segment[0].Text=="*";
                bool qualified=segment.Count==3&&segment[0].Identifier&&segment[1].Text=="."&&segment[2].Text=="*";
                if(bare||qualified)
                {
                    hasWildcard=true;
                    sources??=ReadSources(query,visible,nesting+1);
                    if(qualified)
                    {
                        var matches=sources.Where(t=>AliasEquals(t.Alias??t.Name,segment[0].Text,databaseType)).ToArray();
                        if(matches.Length==1&&CanExpand(matches[0]))parts.Add(new(null,matches));
                        else unknown=true;
                    }
                    else
                    {
                        // Bare * must account for every source. NATURAL and
                        // arbitrary nested/merged join trees remain unknown.
                        int from=-1;
                        for(int j=0;j<query.Count;j++)if(query[j].Text.Equals("FROM",StringComparison.OrdinalIgnoreCase)){from=j;break;}
                        var fromTokens=from<0?Array.Empty<Token>():query.Skip(from+1).TakeWhile(t=>
                            t.Text.ToUpperInvariant() is not ("WHERE" or "GROUP" or "HAVING" or "ORDER" or "LIMIT" or "OFFSET" or "RETURNING" or "QUALIFY")).ToArray();
                        int joins=fromTokens.Count(t=>t.Text.ToUpperInvariant() is "JOIN" or "APPLY");
                        int commas=fromTokens.Count(t=>t.Text==",");
                        var usingTokens=fromTokens.Where(t=>t.Text.Equals("USING",StringComparison.OrdinalIgnoreCase)).ToArray();
                        if(from<0||sources.Count==0||sources.Count!=1+joins+commas||sources.Any(t=>!CanExpand(t))||
                            fromTokens.Any(t=>t.Text.ToUpperInvariant() is "NATURAL" or "PIVOT" or "UNPIVOT" or "APPLY"))
                            unknown=true;
                        else if(usingTokens.Length==0)parts.Add(new(null,sources.ToArray()));
                        else if(usingTokens.Length==1&&sources.Count==2&&joins==1&&commas==0&&
                            databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Sqlite)
                        {
                            int index=tokens.FindIndex(t=>t.Start==usingTokens[0].Start)+1;
                            var names=ExplicitColumnList(index,ClosingParen(index));
                            if(names is not null&&names.Count>0)parts.Add(new(null,sources.ToArray(),names));
                            else unknown=true;
                        }
                        else unknown=true;
                    }
                }
                else if(ReadName() is { } name){named.Add(name);parts.Add(new(name));}
                else unknown=true;
                segment.Clear();
            }
            for(int j=selectIndex+1;j<query.Count;j++)
            {
                var t=query[j];
                if(Clauses.Contains(t.Text))break;
                if(j==selectIndex+1&&t.Text.ToUpperInvariant() is "DISTINCT" or "ALL")continue;
                if(t.Text==",")AddSegment();else segment.Add(t);
            }
            AddSegment();
            if(onlyAliases)
            {
                if(hasWildcard)return UnknownProjection; // unknown collisions with output names
                return new(UniqueNames(named).Where(x=>aliases.Any(a=>AliasEquals(a,x,databaseType))).ToArray());
            }
            if(hasWildcard)
            {
                if(unknown||parts.Count==0)return UnknownProjection;
                if(parts.Count==1&&parts[0].Sources?.Count==1&&parts[0].UsingNames is null)
                    return new(Array.Empty<string>(),parts[0].Sources![0],Complete:true);
                return new(Array.Empty<string>(),Parts:parts,Complete:true);
            }
            var unique=UniqueNames(named);
            return new(unique,Parts:!unknown&&unique.Count!=named.Count?parts:null,Complete:!unknown,Width:segments);
        }

        Projection ProjectedColumns(int open,int close,IReadOnlyList<Cte> visible,int nesting)
        {
            if(close<0||nesting>=8)return UnknownProjection;
            var query=tokens.Skip(open+1).Take(close-open-1).Where(t=>t.Depth==tokens[open].Depth+1).ToArray();
            // A set expression adopts the first SELECT's output names.
            // Parenthesized or WITH-local branches need a full grammar.
            if(query.FirstOrDefault()?.Text.Equals("SELECT",StringComparison.OrdinalIgnoreCase)!=true)return UnknownProjection;
            return ReadProjection(query.TakeWhile(t=>!SetOperator(t.Text)).ToArray(),visible,nesting);
        }

        // SQL permits partial derived/CTE alias lists in some dialects.
        // The entire output is known only when the projection width agrees or
        // the remaining names are independently known.
        int? KnownWidth(int open,int close)
        {
            if(open<0||close<=open)return null;
            var first=tokens.Skip(open+1).Take(close-open-1).Where(t=>t.Depth==tokens[open].Depth+1)
                .TakeWhile(t=>!SetOperator(t.Text)).ToArray();
            if(first.FirstOrDefault()?.Text.Equals("SELECT",StringComparison.OrdinalIgnoreCase)!=true)return null;
            var projection=first.Skip(1).TakeWhile(t=>!Clauses.Contains(t.Text)).ToArray();
            if(projection.Length==0||projection.Any(t=>t.Text=="*"))return null;
            return 1+projection.Count(t=>t.Text==",");
        }

        Projection DeclaredColumns(IReadOnlyList<string>? columns,Projection? underlying=null,int? width=null)
        {
            if(columns is null||columns.Count==0)return UnknownProjection;
            width=underlying?.Width??width;
            IReadOnlyList<string> raw=columns;
            bool complete=width==columns.Count;
            if(underlying is { Complete:true,WildcardSource:null }&&width>columns.Count)
            {
                var existing=underlying.Parts is null?underlying.Names:
                    underlying.Parts.All(p=>p.Name is not null)?underlying.Parts.Select(p=>p.Name!).ToArray():null;
                if(existing is not null&&existing.Count==width)
                {
                    raw=columns.Concat(existing.Skip(columns.Count)).ToArray();complete=true;
                }
            }
            var unique=UniqueNames(raw);
            return new(unique,Parts:complete&&unique.Count!=raw.Count?raw.Select(c=>new SqlCompletionProjectionPart(c)).ToArray():null,
                Complete:complete,Width:width);
        }

        List<Cte> ReadCtes(int queryStart,int queryDepth)
        {
            var result=new List<Cte>();
            for(int i=0;i<tokens.Count;i++)
            {
                if(!tokens[i].Text.Equals("WITH",StringComparison.OrdinalIgnoreCase))continue;
                int cteDepth=tokens[i].Depth;
                if(cteDepth>queryDepth||tokens[i].Start>queryStart||
                    tokens.Skip(i+1).Any(t=>t.Start<queryStart&&t.Depth<cteDepth))continue;
                int next=i+1;
                bool recursive=next<tokens.Count&&tokens[next].Text.Equals("RECURSIVE",StringComparison.OrdinalIgnoreCase);
                if(recursive)next++;
                bool implicitRecursion=databaseType is DatabaseType.SqlServer or DatabaseType.Oracle or DatabaseType.DM;
                var definitions=new List<(string Name,int Open,int Close,IReadOnlyList<string>? Columns)>();
                while(next<tokens.Count&&tokens[next].Depth==cteDepth&&tokens[next].Identifier)
                {
                    var name=tokens[next++].Text;
                    IReadOnlyList<string>? explicitColumns=null;
                    if(next<tokens.Count&&tokens[next].Text=="(")
                    {
                        int close=ClosingParen(next);
                        if(close<0)break;
                        explicitColumns=ExplicitColumnList(next,close);
                        next=close+1;
                    }
                    if(next>=tokens.Count||!tokens[next].Text.Equals("AS",StringComparison.OrdinalIgnoreCase))break;
                    next++;
                    if(next<tokens.Count&&tokens[next].Text.Equals("NOT",StringComparison.OrdinalIgnoreCase))next++;
                    if(next<tokens.Count&&tokens[next].Text.Equals("MATERIALIZED",StringComparison.OrdinalIgnoreCase))next++;
                    int end=ClosingParen(next);
                    if(end<0)break;
                    definitions.Add((name,next,end,explicitColumns));
                    next=end+1;
                    if(next>=tokens.Count||tokens[next].Text!=",")break;
                    next++;
                }
                for(int d=0;d<definitions.Count;d++)
                {
                    var definition=definitions[d];
                    // Recursive WITH exposes self/forward names, but their
                    // inferred wildcard shapes are not recursively guessed.
                    var future=(recursive?definitions.Skip(d):implicitRecursion?definitions.Skip(d).Take(1):Enumerable.Empty<(string Name,int Open,int Close,IReadOnlyList<string>? Columns)>())
                        .Select(x=>new Cte(x.Name,DeclaredColumns(x.Columns,width:KnownWidth(x.Open,x.Close)))).ToArray();
                    if(tokens[definition.Close].Start>=queryStart)
                    {
                        if(recursive||implicitRecursion)
                        {
                            // In a recursive member, the completed first
                            // SELECT is the anchor. It cannot resolve self via
                            // a physical table because the placeholder is visible.
                            if(definition.Columns is null&&tokens.Skip(definition.Open+1).Take(definition.Close-definition.Open-1)
                                .Any(t=>t.Depth==cteDepth+1&&t.Start<queryStart&&SetOperator(t.Text)))
                                future[0]=new(definition.Name,ProjectedColumns(definition.Open,definition.Close,result.Concat(future).ToArray(),0));
                            result.AddRange(future);
                        }
                        break;
                    }
                    var visible=result.Concat(future).ToArray();
                    var projected=ProjectedColumns(definition.Open,definition.Close,visible,0);
                    result.Add(new(definition.Name,definition.Columns is not null?
                        DeclaredColumns(definition.Columns,projected,KnownWidth(definition.Open,definition.Close)):projected));
                }
            }
            return result;
        }

        List<SqlCompletionTable> ReadSources(IReadOnlyList<Token> query,IReadOnlyList<Cte> visible,int nesting=0,int cutoff=int.MaxValue)
        {
            var result=new List<SqlCompletionTable>();
            bool inFrom=false;
            for(int i=0;i<query.Count-1&&query[i].Start<cutoff;i++)
            {
                string keyword=query[i].Text.ToUpperInvariant();
                if(keyword is "FROM" or "JOIN" or "APPLY")inFrom=true;
                else if(Clauses.Contains(keyword)&&keyword is not ("ON" or "USING"))inFrom=false;
                if(keyword is not ("FROM" or "JOIN" or "APPLY" or "UPDATE" or "INTO")&&!(keyword==","&&inFrom))continue;
                int next=i+1;
                var parts=new List<string>();
                Projection? projection=null;
                if(query[next].Text.Equals("LATERAL",StringComparison.OrdinalIgnoreCase))next++;
                if(next>=query.Count||query[next].Start>=cutoff)continue;
                if(query[next].Text=="(")
                {
                    int open=tokens.FindIndex(t=>t.Start==query[next].Start);
                    projection=ProjectedColumns(open,ClosingParen(open),visible,nesting+1);
                    while(next<query.Count&&query[next].Text!=")")next++;
                    next++;
                }
                else
                {
                    while(next<query.Count&&query[next].Identifier&&!AliasStops.Contains(query[next].Text))
                    {
                        parts.Add(query[next++].Text);
                        if(next>=query.Count||query[next].Text!=".")break;
                        next++;
                    }
                }
                if(next<query.Count&&query[next].Text.Equals("AS",StringComparison.OrdinalIgnoreCase))next++;
                string? alias=next<query.Count&&query[next].Identifier&&!AliasStops.Contains(query[next].Text)?query[next].Text:null;
                if(parts.Count>3)continue;
                var cte=parts.Count==1?visible.LastOrDefault(c=>AliasEquals(c.Name,parts[0],databaseType)):null;
                bool tableFunction=parts.Count>0&&next<query.Count&&query[next].Text=="(";
                if(tableFunction)
                {
                    while(next<query.Count&&query[next].Text!=")")next++;
                    next++;
                    if(next<query.Count&&query[next].Text.Equals("AS",StringComparison.OrdinalIgnoreCase))next++;
                    alias=next<query.Count&&query[next].Identifier&&!AliasStops.Contains(query[next].Text)?query[next].Text:null;
                    projection=UnknownProjection;
                }
                bool logical=cte is not null||parts.Count==0||tableFunction;
                var shape=cte?.Shape??projection;
                if(logical&&alias is not null&&next+1<query.Count&&query[next+1].Text=="(")
                {
                    int open=tokens.FindIndex(t=>t.Start==query[next+1].Start);
                    var names=ExplicitColumnList(open,ClosingParen(open));
                    // Only the declared leading names are known.
                    if(names is not null)shape=DeclaredColumns(names,shape);
                }
                result.Add(new(logical?string.Empty:parts.LastOrDefault()??string.Empty,
                    parts.Count>=2?parts[^2]:null,parts.Count==3?parts[0]:null,
                    alias??(logical?parts.LastOrDefault():null),shape?.Names,shape?.WildcardSource,shape?.Parts,shape?.Complete??false));
            }
            return result;
        }

        var ctes=ReadCtes(scopeStart,scopeDepth);
        var clauseToken=scope.LastOrDefault(t=>t.End<=start&&Clauses.Contains(t.Text));
        bool joinedExpression=clause is "ON" or "USING";
        var tables=ReadSources(scope,ctes,cutoff:joinedExpression?clauseToken!.Start:int.MaxValue);
        if(usingColumns)
        {
            // Comma joins bind differently from explicit JOIN chains. Without
            // a join AST the composite left operand is not provable.
            int from=scope.FindIndex(t=>t.Text.Equals("FROM",StringComparison.OrdinalIgnoreCase));
            if(from>=0&&scope.Skip(from+1).Any(t=>t.Start<clauseToken!.Start&&t.Text==","))tables.Clear();
        }
        // Walk outwards only from expression subqueries. Non-LATERAL
        // FROM/JOIN-derived bodies and CTE declarations are boundaries.
        var outer=new List<IReadOnlyList<SqlCompletionTable>>();
        if(select is not null&&queries.Count>1&&!usingColumns)
        {
            var active=queries.ToArray();
            for(int k=1;k<active.Length&&k<=8;k++)
            {
                var child=active[k-1];var parent=active[k];
                int open=tokens.FindLastIndex(t=>t.Start<child.Start&&t.Start>parent.Start&&t.Depth==parent.Depth&&t.Text=="(");
                if(open<1)break;
                bool boundary=false;
                for(int j=open+1;j<tokens.Count&&tokens[j].Start<child.Start;j++)
                {
                    if(tokens[j].Text!="("||tokens[j].Depth>=child.Depth)continue;
                    var prior=tokens[j-1].Text.ToUpperInvariant();
                    if(prior is "AS" or "MATERIALIZED" or "FROM" or "JOIN" or "LATERAL" or "APPLY"){boundary=true;break;}
                }
                string openingContext=tokens[open-1].Text.ToUpperInvariant();
                bool lateral=openingContext=="LATERAL"&&databaseType is DatabaseType.Postgres or DatabaseType.KingbaseES
                    ||openingContext=="APPLY"&&databaseType is DatabaseType.SqlServer or DatabaseType.Oracle;
                if(boundary||!lateral&&openingContext is ("AS" or "MATERIALIZED" or "FROM" or "JOIN" or "LATERAL" or "APPLY"))break;
                var parentScope=ScopeFor(parent);
                var parentClause=parentScope.LastOrDefault(t=>t.Start<tokens[open].Start&&Clauses.Contains(t.Text));
                if(lateral)
                {
                    // A lateral right source can see preceding sources only.
                    // Mixed comma/explicit join precedence is intentionally not inferred.
                    var priorSources=parentScope.Where(t=>t.Start<tokens[open].Start).SkipWhile(t=>!t.Text.Equals("FROM",StringComparison.OrdinalIgnoreCase)).ToArray();
                    if(priorSources.Any(t=>t.Text==",")&&priorSources.Any(t=>t.Text.ToUpperInvariant() is "JOIN" or "APPLY"))break;
                    outer.Add(ReadSources(parentScope,ReadCtes(parent.Start,parent.Depth),cutoff:tokens[open].Start));
                    continue;
                }
                if(parentClause?.Text.ToUpperInvariant() is not ("SELECT" or "WHERE" or "HAVING" or "ON" or "ORDER" or "GROUP"))break;
                outer.Add(ReadSources(parentScope,ReadCtes(parent.Start,parent.Depth),
                    cutoff:parentClause.Text.Equals("ON",StringComparison.OrdinalIgnoreCase)?parentClause.Start:int.MaxValue));
            }
        }
        IReadOnlyList<string>? orderNames=null;
        SqlCompletionTable? orderProjection=null;
        bool restrictUnbound=scopeDepth>0;
        if(clause=="ORDER"&&select is not null)
        {
            bool setOrder=tokens.Any(t=>t.Depth==scopeDepth&&SetOperator(t.Text)&&t.Start<scopeStart
                && !tokens.Any(x=>x.Start>t.Start&&x.Start<scopeStart&&x.Depth<scopeDepth));
            if(setOrder)
            {
                // Find the first SELECT in the same enclosing expression. Do
                // not suggest any last-branch table qualifiers for the final ORDER.
                int enclosing=tokens.FindLastIndex(t=>t.Start<select.Start&&t.Depth<scopeDepth);
                var first=tokens.Skip(enclosing+1).FirstOrDefault(t=>t.Depth==scopeDepth&&t.Start<select.Start&&t.Text.Equals("SELECT",StringComparison.OrdinalIgnoreCase));
                if(first is not null)orderProjection=ReadProjection(ScopeFor(first),ReadCtes(first.Start,first.Depth),0).ToReference();
                tables.Clear();outer.Clear();restrictUnbound=true;
            }
            else orderNames=ReadProjection(scope,ctes,0,onlyAliases:true).Names;
        }
        IReadOnlyList<string>? usedUsing=null;
        if(usingColumns)
            usedUsing=tokens.Where(t=>t.Start>clauseToken!.Start&&t.End<=start&&t.Depth==scopeDepth+1&&t.Identifier).Select(t=>t.Text).ToArray();
        bool quoted=word is not null&&IsQuoted(word.Text);
        var predicate=PredicateAt(tokens,before,start,clause,afterDot,quoted);
        var help=FindFunctionHelp(tokens,caret,databaseType);
        bool functions=expectsColumn&&!afterDot&&!usingColumns&&!quoted&&predicate==SqlPredicateHint.None&&previousText!="AS";
        var ordinary=new SqlCompletionContext(start,finish,prefix,qualifiers,afterDot,expectsTable,expectsColumn,tables,
            autoBoundary||predicate!=SqlPredicateHint.None,usingColumns,
            ctes.Select(c=>c.Name).Distinct(StringComparer.Ordinal).ToArray(),outer,orderNames,usedUsing,restrictUnbound,orderProjection,
            PredicateHint:predicate,QuotedPrefix:quoted,CanSuggestFunctions:functions,ActiveFunction:help?.Function.Name,ActiveArgument:help?.ArgumentIndex??0);
        // Keep the SELECT hot path unchanged. DML target/assignment contexts
        // require a different relation and qualifier policy.
        if(tokens.Count==0||tokens[0].Text.ToUpperInvariant() is not ("WITH" or "INSERT" or "REPLACE" or "UPDATE" or "DELETE" or "MERGE"))return ordinary;
        List<SqlCompletionTable> DmlSources(Token root,IReadOnlyList<Token> sourceTokens,int cutoff)
            =>ReadSources(sourceTokens,ReadCtes(root.Start,0),cutoff:cutoff);
        var dml=ReadDmlContext(tokens,start,finish,caret,scopeDepth,databaseType,ordinary,DmlSources);
        if(dml is not null)
            return ordinary with
            {
                Tables=dml.Tables,ExpectsTable=dml.ExpectsTable,ExpectsColumn=!dml.ExpectsTable,
                IsUsing=false,UsedUsingColumns=null,OrderOutputNames=null,OrderProjection=null,
                TargetColumnsOnly=dml.TargetOnly,UsedTargetColumns=dml.UsedColumns,
                PredicateHint=dml.TargetOnly||dml.ExpectsTable?SqlPredicateHint.None:predicate,
                CanSuggestFunctions=!dml.TargetOnly&&!dml.ExpectsTable&&!afterDot&&!quoted&&predicate==SqlPredicateHint.None&&previousText!="AS",
                RestrictUnboundQualifier=true,OuterScopes=Array.Empty<IReadOnlyList<SqlCompletionTable>>(),
                CommonTableNames=ReadCtes(dml.Root.Start,0).Select(c=>c.Name).Distinct(StringComparer.Ordinal).ToArray(),
                TriggerAtBoundary=autoBoundary||previousText is "(" or "," or "SET" or "RETURNING" or "USING" or "WHERE" or "ON" or "="
            };
        // A direct expression subquery in UPDATE/DELETE may reference the
        // DML target and sources, but not through an intervening derived/CTE boundary.
        if(select is not null&&scopeDepth>0&&!usingColumns&&outer.Count==queries.Count-1)
        {
            var first=queries.Last();
            int open=tokens.FindLastIndex(t=>t.Start<first.Start&&t.Depth==0&&t.Text=="(");
            if(open>0)
            {
                bool blocked=tokens[open-1].Text.ToUpperInvariant() is "AS" or "MATERIALIZED" or "FROM" or "USING" or "JOIN" or "LATERAL" or "APPLY";
                if(!blocked)
                    for(int j=open+1;j<tokens.Count&&tokens[j].Start<first.Start;j++)
                        if(tokens[j].Text=="("&&tokens[j-1].Text.ToUpperInvariant() is ("AS" or "MATERIALIZED" or "FROM" or "JOIN" or "LATERAL" or "APPLY")){blocked=true;break;}
                if(!blocked)
                {
                    var enclosing=ReadDmlContext(tokens,tokens[open].Start,tokens[open].Start,tokens[open].Start,0,databaseType,ordinary,DmlSources);
                    if(enclosing?.AllowOuter==true)outer.Add(enclosing.Tables);
                }
            }
        }
        return ordinary;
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

    public static IReadOnlyList<SqlCompletionTable> ReferencesForQualifier(SqlCompletionContext context,string qualifier,DatabaseType type)
    {
        var local=context.Tables.Where(t=>AliasEquals(t.Alias??t.Name,qualifier,type)).ToArray();
        if(local.Length>0)return local;
        if(context.OuterScopes is not null)
            foreach(var scope in context.OuterScopes)
            {
                var matches=scope.Where(t=>AliasEquals(t.Alias??t.Name,qualifier,type)).ToArray();
                if(matches.Length>0)return matches;
            }
        return Array.Empty<SqlCompletionTable>();
    }

    public static bool QualifiedSourceVisible(SqlCompletionContext context,SqlCompletionTable reference,
        string? database,string? defaultDatabase,DatabaseType type)
    {
        bool restricted=context.RestrictUnboundQualifier||context.Tables.Count>0||context.OuterScopes?.Count>0;
        if(!restricted)return true;
        var expected=Lookup(database,defaultDatabase,type,reference);
        if(expected is null)return false;
        var scopes=new[]{context.Tables}.Concat(context.OuterScopes??Array.Empty<IReadOnlyList<SqlCompletionTable>>());
        foreach(var scope in scopes)
        {
            var matches=scope.Count(t=>t.Alias is null&&Lookup(database,defaultDatabase,type,t)==expected);
            if(matches>0)return matches==1;
        }
        return false;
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
        if (!context.AfterDot || parts.Count is 0 or > 3 || context.ExpectsTable||context.TargetColumnsOnly) return null;
        if (parts.Count == 1)
        {
            Enum.TryParse<DatabaseType>(Connection(roots, connection)?.Connection?.DatabaseType, true, out var databaseType);
            var reference=ReferencesForQualifier(context,parts[0],databaseType);
            if(reference.Count>0)return reference.Count==1?ResolveTable(roots,connection,database,reference[0]):null;
            if(context.Tables.Count>0||context.OuterScopes?.Count>0||context.RestrictUnboundQualifier)return null;
        }
        var physical=new SqlCompletionTable(parts[^1],parts.Count>=2?parts[^2]:null,parts.Count==3?parts[0]:null,null);
        var profile=Connection(roots,connection)?.Connection;
        Enum.TryParse<DatabaseType>(profile?.DatabaseType,true,out var dialect);
        return QualifiedSourceVisible(context,physical,database,profile?.Database,dialect)?ResolveTable(roots,connection,database,physical):null;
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

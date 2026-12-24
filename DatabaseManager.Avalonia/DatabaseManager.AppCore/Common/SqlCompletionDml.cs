using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Common;

public static partial class SqlCompletion
{
    private sealed record DmlScope(Token Root,IReadOnlyList<SqlCompletionTable> Tables,bool ExpectsTable=false,
        bool TargetOnly=false,IReadOnlyList<string>? UsedColumns=null,bool AllowOuter=false);

    private static readonly HashSet<string> DmlNameStops = new(AliasStops,StringComparer.OrdinalIgnoreCase)
    {
        "INSERT","DELETE","MERGE","CONFLICT","DO","DEFAULT","OUTPUT","OVERRIDING","MATCHED","REPLACE",
        "IGNORE","ABORT","ROLLBACK","FAIL","ONLY","LOW_PRIORITY","QUICK","HIGH_PRIORITY"
    };

    /// <summary>Read DML source/target grammar at the statement's outer level.
    /// It deliberately does not treat an INSERT target column list as a
    /// table-valued function or guess an unresolved multi-table update target.
    /// </summary>
    private static DmlScope? ReadDmlContext(List<Token> tokens,int start,int finish,int caret,int scopeDepth,
        DatabaseType type,SqlCompletionContext ordinary,
        Func<Token,IReadOnlyList<Token>,int,List<SqlCompletionTable>> readSources)
    {
        if(scopeDepth!=0)return null; // SELECT expression scope has its own resolver
        var rootTokens=tokens.Where(t=>t.Depth==0).ToList();
        int rootIndex=rootTokens.FindIndex(t=>t.Text.ToUpperInvariant() is "SELECT" or "INSERT" or "REPLACE" or "UPDATE" or "DELETE" or "MERGE");
        if(rootIndex<0||rootTokens[rootIndex].Text.Equals("SELECT",StringComparison.OrdinalIgnoreCase)||rootTokens[rootIndex].Start>=caret)return null;
        var root=rootTokens[rootIndex];
        string operation=root.Text.ToUpperInvariant();
        bool pg=type is DatabaseType.Postgres or DatabaseType.KingbaseES;
        bool sqlite=type==DatabaseType.Sqlite;
        bool sqlServer=type==DatabaseType.SqlServer;
        bool insert=operation is "INSERT" or "REPLACE";
        bool update=operation=="UPDATE";
        bool delete=operation=="DELETE";
        bool merge=operation=="MERGE";
        if(operation=="REPLACE"&&!sqlite&&type!=DatabaseType.MySql)return null;

        bool Is(int index,string text)=>index>=0&&index<rootTokens.Count&&rootTokens[index].Text.Equals(text,StringComparison.OrdinalIgnoreCase);
        int Find(string text,int from)=>rootTokens.FindIndex(Math.Max(0,from),t=>t.Text.Equals(text,StringComparison.OrdinalIgnoreCase));
        int Min(params int[] values)=>values.Where(v=>v>=0).DefaultIfEmpty(rootTokens.Count).Min();

        int targetIndex=rootIndex+1;
        if(sqlite&&(insert||update)&&Is(targetIndex,"OR"))
        {
            if(targetIndex+1>=rootTokens.Count||rootTokens[targetIndex+1].Text.ToUpperInvariant() is not ("ABORT" or "ROLLBACK" or "FAIL" or "IGNORE" or "REPLACE"))return null;
            targetIndex+=2;
        }
        if(insert||merge)
        {
            if(Is(targetIndex,"INTO"))targetIndex++;
            else if(!sqlServer)return null;
        }
        if(delete)
        {
            if(!Is(targetIndex,"FROM"))return null; // dialect-specific multi-table DELETE is not inferred
            targetIndex++;
        }
        if(pg&&Is(targetIndex,"ONLY"))targetIndex++;
        int next=targetIndex;
        var names=new List<string>();
        while(next<rootTokens.Count&&rootTokens[next].Identifier&&!DmlNameStops.Contains(rootTokens[next].Text))
        {
            names.Add(rootTokens[next++].Text);
            if(!Is(next,"."))break;
            next++;
        }
        if(names.Count is 0 or >3||Is(next-1,"."))return null;
        if(pg&&Is(next,"*"))next++; // PostgreSQL inheritance marker, not a wildcard projection
        string? alias=null;
        if(Is(next,"AS"))
        {
            next++;
            if(next>=rootTokens.Count||!rootTokens[next].Identifier||DmlNameStops.Contains(rootTokens[next].Text))return null;
            alias=rootTokens[next++].Text;
        }
        else if(next<rootTokens.Count&&rootTokens[next].Identifier&&!DmlNameStops.Contains(rootTokens[next].Text))
            alias=rootTokens[next++].Text;
        if(caret<=rootTokens[next-1].End)return null; // editing the target itself: ordinary table completion
        var target=new SqlCompletionTable(names[^1],names.Count>=2?names[^2]:null,names.Count==3?names[0]:null,alias);
        var targetScope=new[]{target};
        DmlScope Target(IReadOnlyList<string>? used=null)=>new(root,targetScope,TargetOnly:true,UsedColumns:used);
        DmlScope Unknown()=>new(root,Array.Empty<SqlCompletionTable>(),TargetOnly:true);
        DmlScope Expression(IReadOnlyList<SqlCompletionTable> sources,bool allowOuter=false)=>new(root,sources,AllowOuter:allowOuter);

        int Close(int open)
        {
            if(!Is(open,"("))return -1;
            return rootTokens.FindIndex(open+1,t=>t.Text==")");
        }
        bool InList(int open)
        {
            if(!Is(open,"(")||caret<=rootTokens[open].Start)return false;
            int close=Close(open);
            return close<0||caret<=rootTokens[close].Start;
        }
        IReadOnlyList<string>? UsedList(int open)
        {
            int close=Close(open);
            int end=close<0?int.MaxValue:rootTokens[close].Start;
            // Only a simple identifier/comma list is unambiguous. Do not
            // infer expression conflict targets such as lower(name).
            var list=tokens.Where(t=>t.Start>rootTokens[open].Start&&t.Start<end).ToArray();
            if(list.Any(t=>t.Depth!=1||!(t.Identifier||t.Text==",")))return null;
            for(int i=0;i<list.Length;i++)if(i%2==0?!list[i].Identifier:list[i].Text!=",")return null;
            return list.Where(t=>t.Identifier&&(t.End<=start||t.Start>=finish)).Select(t=>t.Text).ToArray();
        }

        // Parse the top-level SET assignment containing the caret. Only its
        // left side uses unqualified target columns. RHS expressions can see
        // all valid sources. Ignore commas/equality in nested expressions.
        DmlScope Assignment(int set,int end,IReadOnlyList<SqlCompletionTable> sources,bool allowOuter)
        {
            int segment=set+1;
            int activeEqual=-1;
            bool active=false;
            var used=new List<string>();
            int lhsCursor=0;
            for(int i=set+1;i<=end;i++)
            {
                if(i<end&&!Is(i,","))continue;
                int stop=i;
                int equal=-1;
                for(int j=segment;j<stop;j++)if(Is(j,"=")){equal=j;break;}
                int segmentStart=segment>0?rootTokens[segment-1].End:root.End;
                int segmentEnd=stop<rootTokens.Count?rootTokens[stop].Start:int.MaxValue;
                if(caret>=segmentStart&&caret<=segmentEnd){active=true;activeEqual=equal;}
                // Exclude simple prior/other assigned names but not the
                // identifier currently being replaced.
                if(equal>=0)
                {
                    int lhsStart=segment<rootTokens.Count?rootTokens[segment].Start:segmentEnd;
                    int lhsEnd=rootTokens[equal].Start;
                    // Assignment ranges increase monotonically. Scan the
                    // underlying token list once rather than rescan a large
                    // statement for every assigned column.
                    while(lhsCursor<tokens.Count&&tokens[lhsCursor].Start<lhsStart)lhsCursor++;
                    int lhsStop=lhsCursor;
                    while(lhsStop<tokens.Count&&tokens[lhsStop].End<=lhsEnd)lhsStop++;
                    var lhs=tokens.GetRange(lhsCursor,lhsStop-lhsCursor).ToArray();
                    lhsCursor=lhsStop;
                    bool tuple=lhs.Length>=2&&lhs[0].Text=="("&&lhs[^1].Text==")";
                    if(tuple)lhs=lhs.Skip(1).Take(lhs.Length-2).ToArray();
                    if(lhs.Length>0&&lhs.Select((t,j)=>j%2==0?t.Identifier:t.Text==",").All(x=>x))
                        foreach(var item in lhs.Where(t=>t.Identifier&&(t.End<=start||t.Start>=finish)))used.Add(item.Text);
                }
                segment=i+1;
            }
            return active&&(activeEqual<0||caret<=rootTokens[activeEqual].Start)?Target(used):Expression(sources,allowOuter);
        }

        List<SqlCompletionTable> ExtraSources(int sourceIndex,int end,int cutoff=int.MaxValue)
        {
            if(sourceIndex<0||sourceIndex>=end)return new();
            var query=rootTokens.Skip(sourceIndex).Take(end-sourceIndex).ToArray();
            // DELETE/MERGE USING introduces a relation, unlike JOIN USING.
            if(query[0].Text.Equals("USING",StringComparison.OrdinalIgnoreCase))query[0]=query[0] with {Text="FROM"};
            return readSources(root,query,cutoff);
        }
        IReadOnlyList<SqlCompletionTable> Combine(IEnumerable<SqlCompletionTable> extras)
            =>targetScope.Concat(sqlServer?extras.Where(t=>t!=target):extras).ToArray();

        int returning=(pg||sqlite)?Find("RETURNING",next):-1;
        int output=sqlServer?Find("OUTPUT",next):-1;
        if(output>=0&&caret>=rootTokens[output].End)
        {
            int outputEnd=Min(Find("FROM",output+1),Find("WHERE",output+1),Find("VALUES",output+1),Find("SELECT",output+1),Find("INTO",output+1));
            if(outputEnd==rootTokens.Count||caret<=rootTokens[outputEnd].Start)return Unknown();
        }
        bool inReturning=returning>=0&&caret>=rootTokens[returning].End;
        if(insert)
        {
            if(InList(next))
            {
                var used=UsedList(next);
                return used is null?Unknown():Target(used);
            }
            if(inReturning)return sqlite?Target():Expression(targetScope);
            if(pg||sqlite)
            {
                int conflict=-1;
                for(int i=next;i+1<rootTokens.Count;i++)
                    if(rootTokens[i+1].End<=caret&&Is(i,"ON")&&Is(i+1,"CONFLICT"))conflict=i+1;
                if(conflict>=0)
                {
                    if(InList(conflict+1))
                    {
                        var used=UsedList(conflict+1);
                        return used is null?Unknown():Target(used);
                    }
                    int doIndex=Find("DO",conflict+1);
                    int where=Find("WHERE",conflict+1);
                    if(doIndex<0||rootTokens[doIndex].Start>=caret)
                        return where>=0&&rootTokens[where].End<=caret?Target():Unknown();
                    if(Is(doIndex+1,"UPDATE")&&Is(doIndex+2,"SET"))
                    {
                        var excluded=new SqlCompletionTable(string.Empty,null,null,"excluded",Array.Empty<string>(),target,CompleteOutput:true);
                        var sources=new[]{target,excluded};
                        int set=doIndex+2;
                        int end=Min(Find("WHERE",set+1),returning,Find("ON",set+1));
                        if(caret>=rootTokens[set].End&&(end==rootTokens.Count||caret<=rootTokens[end].Start))
                            return Assignment(set,end,sources,false);
                        if(caret>=rootTokens[set].End)return Expression(sources);
                    }
                    return Unknown(); // DO NOTHING and non-assignment conflict syntax
                }
            }
            // INSERT SELECT's own sources must not inherit the destination.
            int select=Find("SELECT",next);
            if(select>=0&&rootTokens[select].Start<caret)return null;
            // VALUES / DEFAULT VALUES are not expressions over target columns.
            return next<rootTokens.Count&&rootTokens[next].Start<caret?Expression(Array.Empty<SqlCompletionTable>()):null;
        }
        if(update)
        {
            int set=Find("SET",next);
            if(set<0)return null;
            // A multi-target UPDATE JOIN is not the single-target grammar.
            if(rootTokens.Skip(next).Take(set-next).Any(t=>t.Text.ToUpperInvariant() is "JOIN" or "APPLY" or ","))return Unknown();
            int from=Find("FROM",set+1);
            int where=Find("WHERE",set+1);
            int sourceEnd=Min(where,returning,Find("OUTPUT",set+1));
            // Do not truncate SQL Server FROM merely because OUTPUT appeared
            // before it. OUTPUT pseudo relations require their own grammar.
            if(sqlServer&&from>=0&&sourceEnd<from)sourceEnd=Min(where,returning);
            var extras=ExtraSources(from,sourceEnd);
            if(sqlServer&&names.Count==1&&alias is null&&from>=0)
            {
                var matches=extras.Where(t=>AliasEquals(t.Alias??t.Name,target.Name,type)).ToArray();
                if(matches.Length!=1)return Unknown();
                target=matches[0];targetScope=new[]{target};
            }
            var sources=Combine(extras);
            if(inReturning)return sqlite?Target():Expression(sources,allowOuter:true);
            int setEnd=Min(from,where,returning,Find("OUTPUT",set+1));
            if(caret>=rootTokens[set].End&&(setEnd==rootTokens.Count||caret<=rootTokens[setEnd].Start))
                return Assignment(set,setEnd,sources,true);
            if(where>=0&&caret>=rootTokens[where].End)return Expression(sources,true);
            if(from>=0&&caret>=rootTokens[from].End)
            {
                if(ordinary.IsUsing)return Unknown(); // target is not part of a FROM join's USING operand
                if(ordinary.ExpectsTable)return new(root,Array.Empty<SqlCompletionTable>(),ExpectsTable:true);
                int on=rootTokens.FindLastIndex(t=>t.Start<caret&&t.Start>rootTokens[from].Start&&t.Text.Equals("ON",StringComparison.OrdinalIgnoreCase));
                if(on>=0)return Expression(Combine(ExtraSources(from,sourceEnd,rootTokens[on].Start)));
            }
            return null;
        }
        if(delete)
        {
            // SQL Server DELETE alias FROM ... and MySQL multi-table DELETE
            // have a different target grammar. Do not guess an alias table.
            if(!pg&&(Find("FROM",next)>=0||Find("USING",next)>=0||Find("JOIN",next)>=0))return Unknown();
            int where=Find("WHERE",next);
            int usingSource=pg?Find("USING",next):-1;
            int sourceEnd=Min(where,returning);
            var extras=ExtraSources(usingSource,sourceEnd);
            var sources=Combine(extras);
            if(inReturning)return sqlite?Target():Expression(sources,true);
            if(where>=0&&caret>=rootTokens[where].End)return Expression(sources,true);
            if(usingSource>=0&&caret>=rootTokens[usingSource].End)
            {
                int laterUsing=Find("USING",usingSource+1);
                if(laterUsing>=0&&rootTokens[laterUsing].End<=caret&&ordinary.IsUsing)return Unknown();
                int on=rootTokens.FindLastIndex(t=>t.Start<caret&&t.Start>rootTokens[usingSource].Start&&t.Text.Equals("ON",StringComparison.OrdinalIgnoreCase));
                if(on>=0&&!ordinary.ExpectsTable)return Expression(Combine(ExtraSources(usingSource,sourceEnd,rootTokens[on].Start)));
                return new(root,Array.Empty<SqlCompletionTable>(),ExpectsTable:true);
            }
            return null;
        }
        if(merge&&(pg||sqlServer))
        {
            int usingSource=Find("USING",next);
            int on=usingSource<0?-1:Find("ON",usingSource+1);
            int when=on<0?-1:Find("WHEN",on+1);
            if(usingSource>=0&&caret>=rootTokens[usingSource].End&&(on<0||caret<rootTokens[on].End))
                return new(root,Array.Empty<SqlCompletionTable>(),ExpectsTable:true);
            if(on>=0&&caret>=rootTokens[on].End&&(when<0||caret<rootTokens[when].Start))
            {
                var extras=ExtraSources(usingSource,on);
                // Only a single, explicitly identified source. WHEN branch
                // visibility (BY SOURCE/BY TARGET) is a different grammar.
                return extras.Count==1?Expression(Combine(extras)):Unknown();
            }
            if(when>=0&&caret>=rootTokens[when].Start)return Unknown();
        }
        return null;
    }
}

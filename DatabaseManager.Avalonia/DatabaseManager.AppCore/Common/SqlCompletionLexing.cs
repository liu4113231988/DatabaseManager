using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Common;

public static partial class SqlCompletion
{
    private enum LexKind { Space, Identifier, Literal, Comment, Symbol, Ambiguous }
    private readonly record struct Lexeme(int End,LexKind Kind);
    private static bool IsWordStart(char c)=>char.IsLetter(c)||c=='_';
    private static bool IsWordPart(char c)=>char.IsLetterOrDigit(c)||c is '_' or '$' or '#';

    private static int QuoteEnd(string sql,int start,char close,bool escapes)
    {
        int i=start+1;
        while(i<sql.Length)
        {
            char c=sql[i++];
            if(escapes&&c=='\\'&&i<sql.Length){i++;continue;}
            if(c!=close)continue;
            if(i<sql.Length&&sql[i]==close){i++;continue;}
            return i;
        }
        return i;
    }

    private static Lexeme ReadLexeme(string sql,int start,DatabaseType type)
    {
        int n=sql.Length,i=start+1;
        char c=sql[start],next=i<n?sql[i]:'\0';
        bool pg=type is DatabaseType.Postgres or DatabaseType.KingbaseES, mysql=type==DatabaseType.MySql;
        if(char.IsWhiteSpace(c))
        {
            while(i<n&&char.IsWhiteSpace(sql[i]))i++;
            return new(i,LexKind.Space);
        }
        if(c=='-'&&next=='-' || mysql&&c=='#')
        {
            bool ambiguous=mysql&&c=='-'&&start+2<n&&!char.IsWhiteSpace(sql[start+2])&&!char.IsControl(sql[start+2]);
            while(i<n&&sql[i] is not ('\r' or '\n'))i++;
            return new(i,ambiguous?LexKind.Ambiguous:LexKind.Comment);
        }
        if(c=='/'&&next=='*')
        {
            int depth=1;i++;bool ambiguous=mysql&&i<n&&sql[i]=='!';
            while(i<n&&depth>0)
            {
                if(i+1<n&&sql[i]=='/'&&sql[i+1]=='*')
                {if(type is not (DatabaseType.SqlServer or DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Unknown))ambiguous=true;depth++;i+=2;}
                else if(i+1<n&&sql[i]=='*'&&sql[i+1]=='/'){depth--;i+=2;}
                else i++;
            }
            return new(i,ambiguous?LexKind.Ambiguous:LexKind.Comment);
        }
        if(pg&&(c is 'e' or 'E')&&next=='\'')
            return new(QuoteEnd(sql,i,'\'',true),LexKind.Literal);
        if((type is DatabaseType.Oracle or DatabaseType.DM)&&(c is 'q' or 'Q'||(c is 'n' or 'N')&&(next is 'q' or 'Q')&&i+1<n&&sql[i+1]=='\''))
        {
            if(c is 'n' or 'N')i++;
            if(i+1<n&&sql[i]=='\'')
            {
                char opener=sql[i+1];
                char close=opener switch {'['=>']','{'=>'}','('=>')','<'=>'>',_=>opener};
                i+=2;
                while(i+1<n&&(sql[i]!=close||sql[i+1]!='\''))i++;
                return new(Math.Min(n,i+2),LexKind.Literal);
            }
            i=start+1;
        }
        if(c is '\'' or '"' or '[' or '`')
        {
            char close=c=='['?']':c;
            int normal=QuoteEnd(sql,start,close,false);
            // If session string modes can disagree, do not invent a boundary.
            if((pg&&c=='\''||mysql&&(c is '\'' or '"'))&&sql.AsSpan(start,normal-start).Contains('\\'))
            {
                int escaped=QuoteEnd(sql,start,close,true);
                if(normal!=escaped)return new(Math.Max(normal,escaped),LexKind.Ambiguous);
            }
            // ANSI_QUOTES / QUOTED_IDENTIFIER are session-specific; prefer
            // unambiguous backticks / brackets for metadata identifiers.
            return new(normal,c=='\''||(mysql||type==DatabaseType.SqlServer)&&c=='"'?LexKind.Literal:LexKind.Identifier);
        }
        if(c=='$')
        {
            int tagEnd=i;
            while(tagEnd<n&&(char.IsLetterOrDigit(sql[tagEnd])||sql[tagEnd]=='_'))tagEnd++;
            if(tagEnd<n&&sql[tagEnd]=='$'&&(tagEnd==i||char.IsLetter(next)||next=='_'))
            {
                string tag=sql[start..(tagEnd+1)];
                int end=sql.IndexOf(tag,tagEnd+1,StringComparison.Ordinal);
                return new(end<0?n:end+tag.Length,LexKind.Literal);
            }
        }
        if(IsWordStart(c)||type==DatabaseType.SqlServer&&c=='#')
        {
            while(i<n&&IsWordPart(sql[i])&&(!mysql||sql[i]!='#'))i++;
            return new(i,LexKind.Identifier);
        }
        if(char.IsDigit(c))
        {
            while(i<n&&char.IsDigit(sql[i]))i++;
            if(i+1<n&&sql[i]=='.'&&char.IsDigit(sql[i+1]))
            {
                i++;while(i<n&&char.IsDigit(sql[i]))i++;
            }
        }
        return new(i,LexKind.Symbol);
    }

    // Parameter markers are recognized only in executable SQL. Reuse the editor's
    // dialect lexer so a quoted identifier, comment or dollar body cannot become a value.
    internal static IEnumerable<(int Start, int End, string Name)> ParameterTokens(string sql, DatabaseType type)
    {
        for (int i = 0; i < sql.Length;)
        {
            // '[' also opens a subscript (and can contain a parameter) outside T-SQL/SQLite.
            if (sql[i] == '[' && type is not (DatabaseType.SqlServer or DatabaseType.Sqlite or DatabaseType.Unknown))
            { i++; continue; }
            var token = ReadLexeme(sql, i, type);
            if (token.Kind == LexKind.Ambiguous)
                throw new InvalidOperationException("参数替换遇到依赖会话模式的 SQL 引号或注释；请改用无歧义的写法或关闭参数面板。");
            if (token.Kind == LexKind.Symbol && sql[i] is '@' or ':')
            {
                int start = i++;
                if (i < sql.Length && sql[i] == sql[start]) { i++; continue; } // ::cast / @@system
                if (i < sql.Length && (char.IsAsciiLetter(sql[i]) || sql[i] == '_'))
                {
                    i++;
                    while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                    yield return (start, i, sql[(start + 1)..i]);
                }
                continue;
            }
            i = token.End;
        }
    }

    private static bool IsGoLine(string sql,int start,int end,out int lineEnd)
    {
        lineEnd=end;
        if(!sql.AsSpan(start,end-start).Equals("GO",StringComparison.OrdinalIgnoreCase))return false;
        for(int j=start-1;j>=0&&sql[j] is not ('\r' or '\n');j--)
            if(!char.IsWhiteSpace(sql[j]))return false;
        int i=end;
        while(i<sql.Length&&sql[i] is ' ' or '\t')i++;
        if(i>end){while(i<sql.Length&&char.IsAsciiDigit(sql[i]))i++;while(i<sql.Length&&sql[i] is ' ' or '\t')i++;}
        if(i+1<sql.Length&&sql[i]=='-'&&sql[i+1]=='-')
            while(i<sql.Length&&sql[i] is not ('\r' or '\n'))i++;
        if(i<sql.Length&&sql[i] is not ('\r' or '\n'))return false;
        lineEnd=i;return true;
    }

    // Shared allocation-light lexical rules for statement boundaries and tokens.
    private static (int Start,int End)? StatementRange(string sql,int caret,DatabaseType type)
    {
        int start=0,depth=0;
        bool tsql=type==DatabaseType.SqlServer,selectSeen=false,setPending=false;
        string? root=null;
        for(int i=0;i<sql.Length;)
        {
            var lexeme=ReadLexeme(sql,i,type);
            int end=lexeme.End;
            if(lexeme.Kind==LexKind.Ambiguous)return null;
            if(type==DatabaseType.MySql&&lexeme.Kind==LexKind.Identifier&&
                sql.AsSpan(i,end-i).Equals("DELIMITER",StringComparison.OrdinalIgnoreCase))
                return null; // client-specific routine/script delimiters are not inferred.
            if(lexeme.Kind==LexKind.Symbol&&sql[i]==';')
            {
                if(i>=caret)return(start,i);
                start=end;depth=0;selectSeen=false;setPending=false;root=null;
            }
            else if(tsql&&lexeme.Kind==LexKind.Identifier)
            {
                if(IsGoLine(sql,i,end,out int lineEnd))
                {
                    if(caret<i)return(start,i);
                    if(caret<=lineEnd)return null;
                    start=lineEnd;depth=0;selectSeen=false;setPending=false;root=null;i=lineEnd;continue;
                }
                if(depth==0)
                {
                    var word=sql.AsSpan(i,end-i);
                    bool isSelect=word.Equals("SELECT",StringComparison.OrdinalIgnoreCase);
                    string? dml=word.Equals("INSERT",StringComparison.OrdinalIgnoreCase)?"INSERT":
                        word.Equals("UPDATE",StringComparison.OrdinalIgnoreCase)?"UPDATE":
                        word.Equals("DELETE",StringComparison.OrdinalIgnoreCase)?"DELETE":
                        word.Equals("MERGE",StringComparison.OrdinalIgnoreCase)?"MERGE":null;
                    bool newStatement=(isSelect&&!setPending&&root is not null&&
                        (selectSeen||root!="INSERT")) || (dml is not null&&root is not null&&root!="MERGE");
                    if(newStatement)
                    {
                        if(caret<i)return(start,i);
                        start=i;root=null;selectSeen=false;setPending=false;
                    }
                    if(isSelect){selectSeen=true;root??="SELECT";}
                    else if(dml is not null)root??=dml;
                    if(word.Equals("UNION",StringComparison.OrdinalIgnoreCase)||word.Equals("INTERSECT",StringComparison.OrdinalIgnoreCase)||word.Equals("EXCEPT",StringComparison.OrdinalIgnoreCase))setPending=true;
                    else if(!word.Equals("ALL",StringComparison.OrdinalIgnoreCase)&&!word.Equals("DISTINCT",StringComparison.OrdinalIgnoreCase))setPending=false;
                }
            }
            else if(lexeme.Kind==LexKind.Symbol)
            {
                if(sql[i]=='(')depth++;
                else if(sql[i]==')')depth=Math.Max(0,depth-1);
            }
            i=end;
        }
        return(start,sql.Length);
    }
}

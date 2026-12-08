using System.Collections.Generic;

namespace SqlAnalyser.Model
{
    public class FetchCursorStatement : Statement
    {
        public TokenInfo CursorName { get; set; }
        public string SqlServerCursorSyntax { get; set; }
        public string PostgreSqlStatusVariable { get; set; }
        public string PostgreSqlBufferVariable { get; set; }
        public List<TokenInfo> Variables { get; set; } = new List<TokenInfo>();
    }
}

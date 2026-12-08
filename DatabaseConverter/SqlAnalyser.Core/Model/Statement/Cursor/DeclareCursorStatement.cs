namespace SqlAnalyser.Model
{
    public class DeclareCursorStatement : Statement
    {
        public TokenInfo CursorName { get; set; }
        public string SqlServerCursorSyntax { get; set; }
        public bool PostgreSqlNoScroll { get; set; }
        public SelectStatement SelectStatement { get; set; }
    }
}

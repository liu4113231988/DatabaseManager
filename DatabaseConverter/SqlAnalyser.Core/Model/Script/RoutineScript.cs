using System.Collections.Generic;

namespace SqlAnalyser.Model
{
    public class RoutineScript : CommonScript
    {
        public RoutineType Type { get; set; }

        public TokenInfo ReturnDataType { get; set; }

        public List<Parameter> Parameters { get; set; } = new List<Parameter>();

        public TableInfo ReturnTable { get; set; }

        public bool IsInlineTableFunction { get; set; }

        public string SqlServerCursorUnsupportedSyntax { get; set; }
        public string PostgreSqlCursorStatusVariable { get; set; }
    }   
}

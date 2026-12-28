using System.Collections.Generic;

namespace SqlAnalyser.Model
{
    public class RaiseErrorStatement: Statement
    {
        public string Severity { get; set; }
        public string State { get; set; }
        public TokenInfo ErrorCode { get; set; }
        public TokenInfo Content { get; set; }
        // PostgreSQL RAISE format parts: literal SQL text or an argument to stringify.
        public List<(string Literal, TokenInfo Argument)> FormatParts { get; set; }
        public string MessageVariableName { get; set; }
    }
}

using System.Collections.Generic;

namespace SqlAnalyser.Model
{
    public class PrintStatement : Statement
    {
        public TokenInfo Content { get; set; }

        /// <summary>消息级别：PostgreSQL 的 NOTICE / WARNING / INFO；其它来源的 PRINT 为空。</summary>
        public string Level { get; set; }

        // USING MESSAGE rejects NULL instead of printing the formatted placeholder <NULL>.
        public bool RequireNonNullArguments { get; set; }

        // MySQL SIGNAL accepts a local variable but not a general expression.
        public string MessageVariableName { get; set; }

        /// <summary>PostgreSQL RAISE 格式串拆分后的片段；与 Content 二选一。</summary>
        public List<(string Literal, TokenInfo Argument)> FormatParts { get; set; }
    }
}

using DatabaseInterpreter.Model;
using SQL.Formatter.Core;
using SQL.Formatter.Language;
using System;
using System.Linq;

namespace DatabaseConverter.Core
{
    public static class SqlFormattingHelper
    {
        private static AbstractFormatter CreateFormatter(DatabaseType databaseType)
        {
            var config = FormatConfig.Builder().Indent("    ").Case(CaseTypes.NONE).Build();
            return databaseType switch
                {
                    DatabaseType.SqlServer => new TSqlFormatter(config),
                    DatabaseType.MySql => new MySqlFormatter(config),
                    DatabaseType.Oracle or DatabaseType.DM => new PlSqlFormatter(config),
                    DatabaseType.Postgres or DatabaseType.KingbaseES => new PostgreSqlFormatter(config),
                    _ => new StandardSqlFormatter(config),
                };
        }
        private static bool SameTokens(AbstractFormatter formatter, string a, string b)
        {
            var tokenizer = formatter.Tokenizer();
            return tokenizer.Tokenize(a).ToList().Select(t => (t.Type, t.Value))
                .SequenceEqual(tokenizer.Tokenize(b).ToList().Select(t => (t.Type, t.Value)));
        }

        public static bool HasSameTokens(string original, string candidate, DatabaseType type)
        {
            try { return SameTokens(CreateFormatter(type), original, candidate); }
            catch (Exception) { return false; }
        }

        /// <summary>仅排版；异常或 token 变化时保留原文，不作为语法校验。</summary>
        public static string Format(string sql, DatabaseType databaseType, out bool hasError)
        {
            hasError = false;
            if (string.IsNullOrWhiteSpace(sql)) return sql;
            try
            {
                var formatter = CreateFormatter(databaseType);
                string formatted = formatter.Format(sql);
                if (SameTokens(formatter, sql, formatted)) return formatted;
            }
            catch (Exception)
            {
                // 不完整或不支持的 SQL 保留原文。
            }
            hasError = true;
            return sql;
        }
    }
}

using Antlr4.Runtime;
using static MySqlParser;

namespace SqlAnalyser.Core
{
    /// <summary>
    /// SqlParserSharp 的 MySqlLexer 会把 ".id" 整段识别成一个 IDENTIFIER，
    /// 使 t.id 这类未加引号的限定列被解析为「列 t + 别名 .id」，转换后输出错误 SQL。
    /// 这里把以点开头的标识符拆回 DOT_SYMBOL + 标识符，起止坐标仍指向源文本，
    /// 保证后续按原始位置恢复与改写 token 不受影响。
    /// </summary>
    internal sealed class MySqlSourceLexer : MySqlLexer
    {
        private IToken pending;

        public MySqlSourceLexer(ICharStream input) : base(input)
        {
        }

        public override IToken NextToken()
        {
            if (this.pending != null)
            {
                IToken token = this.pending;
                this.pending = null;
                return token;
            }

            IToken current = base.NextToken();

            if (current.Type == MySqlParser.IDENTIFIER && current.Text?.Length > 1 && current.Text[0] == '.')
            {
                CommonToken dot = new CommonToken(current)
                {
                    Type = MySqlParser.DOT_SYMBOL,
                    Text = ".",
                    StartIndex = current.StartIndex,
                    StopIndex = current.StartIndex,
                };

                CommonToken identifier = new CommonToken(current)
                {
                    Type = MySqlParser.IDENTIFIER,
                    Text = current.Text.Substring(1),
                    StartIndex = current.StartIndex + 1,
                    StopIndex = current.StopIndex,
                    Column = current.Column + 1,
                };

                this.pending = identifier;

                return dot;
            }

            return current;
        }
    }
}

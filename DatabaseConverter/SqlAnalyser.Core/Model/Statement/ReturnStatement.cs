namespace SqlAnalyser.Model
{
    public class ReturnStatement : Statement
    {
        public TokenInfo Value { get; set; }

        /// <summary>
        /// RETURN (SELECT ...)：标量子查询形式的返回值。
        /// PostgreSQL 的 LANGUAGE sql 函数以末条单列查询作为结果，取值规则与标量子查询一致。
        /// </summary>
        public SelectStatement Query { get; set; }
    }
}

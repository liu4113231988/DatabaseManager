using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Common;

/// <summary>Curated, stable built-in syntax reference; never a claim about
/// the server's configured search path, overload selection or user routines.</summary>
public sealed record SqlBuiltinFunction(string Name,string Signature,string Description,
    IReadOnlyList<string> Parameters)
{
    public bool HasParameters=>Parameters.Count>0;
}

public sealed record SqlFunctionHelp(SqlBuiltinFunction Function,int ArgumentIndex)
{
    public string ActiveParameter=>ArgumentIndex<Function.Parameters.Count?Function.Parameters[ArgumentIndex]:
        Function.Parameters.LastOrDefault()?.EndsWith("…",StringComparison.Ordinal)==true?Function.Parameters[^1]:"超出常见签名（仅供参考）";
    public string Text=>Function.HasParameters?$"{Function.Signature}   ·   参数 {ArgumentIndex+1}：{ActiveParameter}   ·   {Function.Description}":
        $"{Function.Signature}   ·   {Function.Description}";
}

public enum SqlPredicateHint { None, AfterOperand, AfterPredicate, AfterLike, Is, IsNot, InfixNot, BetweenSeparator }

public static class SqlCompletionFunctions
{
    private static SqlBuiltinFunction F(string name,string signature,string detail,params string[] parameters)=>new(name,signature,detail,parameters);
    private static readonly SqlBuiltinFunction[] Common =
    [
        F("ABS","ABS(value)","绝对值","数值"),
        F("ROUND","ROUND(value [, digits])","数值舍入","数值","小数位数"),
        F("LOWER","LOWER(text)","转换为小写","文本"),
        F("UPPER","UPPER(text)","转换为大写","文本"),
        F("TRIM","TRIM(text)","去除首尾字符（常见形式）","文本"),
        F("REPLACE","REPLACE(text, old, new)","替换文本","原文本","查找文本","替换文本"),
        F("COALESCE","COALESCE(value, alternative, ...)","返回首个非 NULL 值","第一个值","后续候选值…"),
        F("NULLIF","NULLIF(value, other)","两值相等时返回 NULL","第一个值","比较值"),
        F("COUNT","COUNT(*) / COUNT(expression)","统计行数或非空值","* 或表达式"),
        F("SUM","SUM(expression)","求和","数值表达式"),
        F("AVG","AVG(expression)","平均值","数值表达式"),
        F("MIN","MIN(expression)","最小值","表达式"),
        F("MAX","MAX(expression)","最大值","表达式"),
        F("CAST","CAST(expression AS type)","显式类型转换","表达式","目标数据类型"),
    ];
    private static readonly SqlBuiltinFunction[] Postgres =
    [
        F("LENGTH","LENGTH(text)","字符长度","文本"),
        F("SUBSTRING","SUBSTRING(text, start [, count])","截取字符串","文本","起始位置","字符数"),
        F("SUBSTR","SUBSTR(text, start [, count])","截取字符串","文本","起始位置","字符数"),
        F("CONCAT","CONCAT(value, ...)","连接文本","待连接值…"),
        F("NOW","NOW()","当前事务时间"),
        F("DATE_TRUNC","DATE_TRUNC(part, timestamp)","截断时间到指定单位","时间单位","时间值"),
        F("DATE_PART","DATE_PART(part, timestamp)","提取时间部分","时间单位","时间值"),
        F("TO_CHAR","TO_CHAR(value, format)","按格式转换为文本","数值或时间","格式"),
        F("TO_DATE","TO_DATE(text, format)","按格式解析日期","日期文本","格式"),
    ];
    private static readonly SqlBuiltinFunction[] Sqlite =
    [
        F("LENGTH","LENGTH(value)","字符数或 BLOB 字节数","文本或 BLOB"),
        F("SUBSTR","SUBSTR(text, start [, count])","截取文本","文本","起始位置","长度"),
        F("IFNULL","IFNULL(value, alternative)","NULL 时取替代值","值","替代值"),
        F("DATE","DATE([value, modifier, ...])","计算日期","时间值","修饰参数…"),
        F("DATETIME","DATETIME([value, modifier, ...])","计算日期时间","时间值","修饰参数…"),
        F("STRFTIME","STRFTIME(format [, value, modifier, ...])","格式化日期时间","格式","时间值","修饰参数…"),
        F("RANDOM","RANDOM()","生成伪随机整数"),
        F("TYPEOF","TYPEOF(value)","返回 SQLite 存储类型","表达式"),
    ];
    private static readonly SqlBuiltinFunction[] SqlServer =
    [
        F("ROUND","ROUND(value, digits [, function])","数值舍入或截断","数值","小数位数","舍入/截断选项"),
        F("LEN","LEN(text)","字符长度（不含尾随空格）","文本"),
        F("SUBSTRING","SUBSTRING(text, start, count)","截取文本","文本","起始位置","长度"),
        F("ISNULL","ISNULL(value, replacement)","NULL 时取替代值","值","替代值"),
        F("GETDATE","GETDATE()","当前数据库服务器日期时间"),
        F("DATEADD","DATEADD(part, number, date)","日期时间加减","日期单位","增量","日期"),
        F("DATEDIFF","DATEDIFF(part, start, end)","指定日期单位边界差值","日期单位","开始时间","结束时间"),
        F("CONCAT","CONCAT(value, ...)","连接文本","待连接值…"),
    ];
    private static readonly SqlBuiltinFunction[] MySql =
    [
        F("CHAR_LENGTH","CHAR_LENGTH(text)","字符长度","文本"),
        F("LENGTH","LENGTH(text)","字节长度","文本"),
        F("SUBSTRING","SUBSTRING(text, start [, count])","截取文本","文本","起始位置","长度"),
        F("IFNULL","IFNULL(value, alternative)","NULL 时取替代值","值","替代值"),
        F("NOW","NOW()","当前日期时间"),
        F("DATE_FORMAT","DATE_FORMAT(date, format)","格式化日期","日期","格式"),
        F("CONCAT","CONCAT(value, ...)","连接文本","待连接值…"),
        F("DATEDIFF","DATEDIFF(end, start)","日期天数差","结束日期","开始日期"),
    ];
    private static readonly SqlBuiltinFunction[] Oracle =
    [
        F("LENGTH","LENGTH(text)","字符长度","文本"),
        F("SUBSTR","SUBSTR(text, start [, count])","截取文本","文本","起始位置","长度"),
        F("NVL","NVL(value, alternative)","NULL 时取替代值","值","替代值"),
        F("TO_CHAR","TO_CHAR(value, format)","格式化数值或日期","值","格式"),
        F("TO_DATE","TO_DATE(text, format)","按格式解析日期","文本","格式"),
        F("ADD_MONTHS","ADD_MONTHS(date, months)","日期加减月份","日期","月数"),
    ];
    private static readonly SqlBuiltinFunction[] DuckDb =
    [
        F("LENGTH","LENGTH(text)","字符长度","文本"),
        F("SUBSTRING","SUBSTRING(text, start [, count])","截取文本","文本","起始位置","长度"),
        F("DATE_TRUNC","DATE_TRUNC(part, timestamp)","按单位截断时间","时间单位","时间值"),
        F("STRFTIME","STRFTIME(timestamp, format)","格式化日期时间","时间值","格式"),
    ];
    private static readonly Dictionary<DatabaseType,IReadOnlyList<SqlBuiltinFunction>> ByDialect=new()
    {
        [DatabaseType.Postgres]=Common.Concat(Postgres).ToArray(),
        [DatabaseType.KingbaseES]=Common.Concat(Postgres).ToArray(),
        [DatabaseType.Sqlite]=Common.Concat(Sqlite).ToArray(),
        [DatabaseType.SqlServer]=Common.Where(f=>f.Name!="ROUND").Concat(SqlServer).ToArray(),
        [DatabaseType.MySql]=Common.Concat(MySql).ToArray(),
        [DatabaseType.Oracle]=Common.Concat(Oracle).ToArray(),
        [DatabaseType.DM]=Common.Concat(Oracle).ToArray(),
        [DatabaseType.DuckDB]=Common.Concat(DuckDb).ToArray(),
    };

    public static IReadOnlyList<SqlBuiltinFunction> For(DatabaseType type)=>ByDialect.GetValueOrDefault(type)??Common;
    public static SqlBuiltinFunction? Find(DatabaseType type,string name)=>For(type).FirstOrDefault(f=>f.Name.Equals(name,StringComparison.OrdinalIgnoreCase));

    /// <summary>Conservative built-in CAST target names, not a user-type catalog.</summary>
    public static IReadOnlyList<string> CastTypes(DatabaseType type)=>type switch
    {
        DatabaseType.Postgres or DatabaseType.KingbaseES => ["INTEGER","BIGINT","NUMERIC","DECIMAL","REAL","DOUBLE PRECISION","TEXT","VARCHAR","CHAR","BOOLEAN","DATE","TIMESTAMP","TIMESTAMPTZ","UUID","JSONB","BYTEA"],
        DatabaseType.Sqlite => ["INTEGER","REAL","TEXT","BLOB","NUMERIC"],
        DatabaseType.SqlServer => ["INT","BIGINT","DECIMAL","NUMERIC","FLOAT","REAL","BIT","NVARCHAR","VARCHAR","NCHAR","CHAR","DATE","DATETIME2","DATETIME","UNIQUEIDENTIFIER","VARBINARY"],
        DatabaseType.MySql => ["SIGNED","UNSIGNED","DECIMAL","CHAR","BINARY","DATE","DATETIME","TIME"],
        DatabaseType.Oracle or DatabaseType.DM => ["NUMBER","VARCHAR2","CHAR","DATE","TIMESTAMP","RAW","NCHAR","NVARCHAR2"],
        DatabaseType.DuckDB => ["INTEGER","BIGINT","DOUBLE","DECIMAL","VARCHAR","BOOLEAN","DATE","TIMESTAMP","UUID"],
        _=>["INTEGER","DECIMAL","CHAR","VARCHAR","DATE","TIMESTAMP"]
    };

    public static IEnumerable<string> PredicateChoices(SqlPredicateHint hint,DatabaseType type)
    {
        bool pg=type is DatabaseType.Postgres or DatabaseType.KingbaseES;
        bool boolean=pg||type is DatabaseType.Sqlite or DatabaseType.MySql or DatabaseType.DuckDB;
        if(hint is SqlPredicateHint.Is or SqlPredicateHint.IsNot)
        {
            yield return "NULL";
            if(hint==SqlPredicateHint.Is)yield return "NOT NULL";
            if(boolean)
            {
                yield return "TRUE";yield return "FALSE";
                if(hint==SqlPredicateHint.Is){yield return "NOT TRUE";yield return "NOT FALSE";}
            }
            yield break;
        }
        if(hint==SqlPredicateHint.BetweenSeparator){yield return "AND";yield break;}
        if(hint is SqlPredicateHint.AfterPredicate or SqlPredicateHint.AfterLike)
        {yield return "AND";yield return "OR";if(hint==SqlPredicateHint.AfterLike)yield return "ESCAPE";yield break;}
        if(hint==SqlPredicateHint.InfixNot)
        {
            yield return "LIKE";if(pg)yield return "ILIKE";yield return "IN";yield return "BETWEEN";yield break;
        }
        if(hint!=SqlPredicateHint.AfterOperand)yield break;
        foreach(var value in new[]{"AND","OR","IS NULL","IS NOT NULL","LIKE","NOT LIKE","IN","NOT IN","BETWEEN","NOT BETWEEN","=","<>","<","<=",">",">="})yield return value;
        if(pg){yield return "ILIKE";yield return "NOT ILIKE";}
    }
}

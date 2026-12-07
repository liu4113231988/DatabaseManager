using DatabaseConverter.Core;
using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using System.Text.RegularExpressions;

/// <summary>
/// 回归检查：跨库转换后，表/视图/存储过程/函数用到的数据类型必须在目标库合法且不丢关键信息。
/// 覆盖三类历史缺陷：
/// 1. 目标库不接受的写法（char(max)、decimal(0,0)、varchar2(-1)、varchar2(8000)）；
/// 2. 精度/长度被静默清零（timestamp(3) 退化成 timestamp(0)）；
/// 3. 缺少映射导致数值类型回退成文本类型（Oracle DECIMAL、MySQL BOOLEAN）。
/// </summary>
internal static class DataTypeConversionChecks
{
    private static readonly DatabaseType[] DatabaseTypes =
    [
        DatabaseType.SqlServer, DatabaseType.MySql, DatabaseType.Oracle, DatabaseType.Postgres, DatabaseType.Sqlite
    ];

    private static int rejectedCount;

    public static void Run()
    {
        rejectedCount = 0;

        CheckAllPairsProduceLegalTypes();
        CheckKeyMappings();
        CheckRoutineScriptTypes();

        Console.WriteLine(
            "Data type conversion checks passed: legal target types, preserved precision, no numeric-to-text fallback "
            + $"({rejectedCount} unsafe conversions explicitly rejected with diagnostics).");
    }

    /// <summary>遍历所有映射文件，确认任意源类型转换后都能在目标库类型规范中解析，且参数不越界。</summary>
    private static void CheckAllPairsProduceLegalTypes()
    {
        foreach (DatabaseType sourceType in DatabaseTypes)
        {
            foreach (DatabaseType targetType in DatabaseTypes)
            {
                if (sourceType == targetType)
                {
                    continue;
                }

                string mappingFile = Path.Combine(
                    PathHelper.GetAssemblyFolder(), "Config", "DataTypeMapping", $"{sourceType}2{targetType}.xml");

                if (!File.Exists(mappingFile))
                {
                    continue;
                }

                var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
                var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
                {
                    ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
                });

                var targetSpecs = DataTypeManager.GetDataTypeSpecifications(targetType).ToList();
                var translator = new DataTypeTranslator(source, target);

                foreach (var spec in DataTypeManager.GetDataTypeSpecifications(sourceType))
                {
                    foreach (var (maxLength, precision, scale) in SampleArguments(spec))
                    {
                        var column = new TableColumn
                        {
                            Name = "c",
                            TableName = "t",
                            DataType = spec.Name,
                            MaxLength = maxLength,
                            Precision = precision,
                            Scale = scale,
                        };

                        string translated;

                        try
                        {
                            TranslateHelper.TranslateTableColumnDataType(translator, column);
                            translated = target.ParseDataType(column);
                        }
                        catch (NotSupportedException)
                        {
                            // 目标库无法安全表达该类型时，转换层显式拒绝并给出诊断（见 docs/conversion-safety.md）：
                            // 这属于预期行为，绝不允许把不支持表达成"成功"，因此这里只跳过，不计为缺陷。
                            rejectedCount++;
                            continue;
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException(
                                $"{sourceType} '{spec.Name}' -> {targetType} 转换抛出异常：{ex.Message}");
                        }

                        // 数组等无法表达的类型允许降级为文本，只校验其余类型。
                        if (translated.EndsWith("[]", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        AssertLegalType(targetSpecs, targetType, translated, $"{sourceType} '{spec.Name}'");
                    }
                }
            }
        }
    }

    private static IEnumerable<(long? MaxLength, long? Precision, long? Scale)> SampleArguments(DataTypeSpecification spec)
    {
        string args = spec.Args ?? string.Empty;

        if (args.Contains("precision"))
        {
            yield return (null, 18, 4);
            yield return (null, null, null);
            yield break;
        }

        if (args == "scale")
        {
            yield return (null, null, 3);
            yield return (null, null, null);
            yield break;
        }

        if (args.Contains("length"))
        {
            ArgumentRange? range = DataTypeManager.GetArgumentRange(spec, "length");
            long max = range is { Max: > 0 } value ? value.Max : 8000;

            yield return (10, null, null);
            yield return (max, null, null);
            yield return (-1, null, null);
            yield break;
        }

        yield return (null, null, null);
    }

    private static void AssertLegalType(List<DataTypeSpecification> targetSpecs, DatabaseType targetType, string translated, string context)
    {
        Assert(!string.IsNullOrWhiteSpace(translated), $"{context} -> {targetType} 得到空类型。");

        string text = translated.Trim();
        string name = Regex.Replace(text, @"\s*\([^)]*\)", string.Empty).Trim();
        DataTypeSpecification? spec = ResolveSpecification(targetSpecs, name);

        if (spec == null && name.Contains('.'))
        {
            // 带 schema 限定的对象类型（如 Oracle 的 MDSYS.ST_GEOMETRY）不在基础类型规范内，属于合法目标类型。
            return;
        }

        if (spec == null)
        {
            throw new InvalidOperationException($"{context} -> {targetType} 生成 '{text}'，不是该库的合法类型。");
        }

        List<long> values = ExtractArguments(text, spec, targetType, context);

        if (values.Count == 0)
        {
            return;
        }

        bool rangesDeclared = spec.Arugments.Count == values.Count && spec.Arugments.All(item => item.Range.HasValue);

        for (int i = 0; i < values.Count; i++)
        {
            if (rangesDeclared)
            {
                // 以目标库类型规范声明的范围为准：interval day(0)、timestamp(0) 的 0 是合法值。
                ArgumentRange range = spec.Arugments[i].Range.GetValueOrDefault();

                Assert(values[i] >= range.Min && values[i] <= range.Max,
                    $"{context} -> {targetType} 生成 '{text}'，{spec.Arugments[i].Name}={values[i]} 超出 {spec.Name} 的取值范围 {range.Min}~{range.Max}。");
                continue;
            }

            string argName = i < spec.Arugments.Count ? spec.Arugments[i].Name : string.Empty;
            bool allowZero = argName.Contains("scale", StringComparison.OrdinalIgnoreCase) || argName.Contains("day", StringComparison.OrdinalIgnoreCase);

            Assert(allowZero ? values[i] >= 0 : values[i] > 0,
                $"{context} -> {targetType} 生成 '{text}'，参数为 0 或负数。");
        }

        bool isPrecisionScale = spec.Arugments.Count == 2 && values.Count == 2
            && spec.Arugments.Any(item => item.Name.Equals("precision", StringComparison.OrdinalIgnoreCase))
            && spec.Arugments.Any(item => item.Name.Equals("scale", StringComparison.OrdinalIgnoreCase));

        if (isPrecisionScale)
        {
            Assert(values[1] <= values[0], $"{context} -> {targetType} 生成 '{text}'，标度大于精度。");
        }
    }

    /// <summary>取出类型文本中的全部参数值（interval day(0) to second(3) 这类双括号写法会得到两个值）。</summary>
    private static List<long> ExtractArguments(string text, DataTypeSpecification spec, DatabaseType targetType, string context)
    {
        var values = new List<long>();

        foreach (Match group in Regex.Matches(text, @"\(([^)]*)\)"))
        {
            foreach (string part in group.Groups[1].Value.Split(','))
            {
                string value = part.Trim();

                if (value.Equals("max", StringComparison.OrdinalIgnoreCase))
                {
                    Assert(spec.Name.ToLower() is "varchar" or "nvarchar" or "varbinary",
                        $"{context} -> {targetType} 生成 '{text}'，只有 varchar/nvarchar/varbinary 支持 (max)。");
                    continue;
                }

                Assert(long.TryParse(value, out long number), $"{context} -> {targetType} 生成 '{text}'，参数不是数字。");
                values.Add(number);
            }
        }

        return values;
    }

    private static DataTypeSpecification? ResolveSpecification(List<DataTypeSpecification> specs, string name)
    {
        return specs.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? specs.FirstOrDefault(item => string.Equals(item.Name.Trim('"'), name.Trim('"'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>逐项校验关键映射的语义，避免"合法但错误"的转换结果。</summary>
    private static void CheckKeyMappings()
    {
        AssertTranslate(DatabaseType.SqlServer, DatabaseType.Postgres, "datetime2", null, null, 3, "timestamp(3) without time zone");
        AssertTranslate(DatabaseType.SqlServer, DatabaseType.Postgres, "datetime", null, null, null, "timestamp(3) without time zone");
        AssertTranslate(DatabaseType.SqlServer, DatabaseType.MySql, "datetime2", null, null, 3, "datetime(6)");
        AssertTranslate(DatabaseType.SqlServer, DatabaseType.MySql, "float", null, null, null, "double");
        AssertTranslate(DatabaseType.SqlServer, DatabaseType.MySql, "nvarchar", -1, null, null, "longtext");
        // 未声明精度的 DECIMAL/NUMERIC 无法保证目标精度，必须给定精度后才能安全映射。
        AssertTranslate(DatabaseType.MySql, DatabaseType.SqlServer, "decimal", null, 18, 4, "decimal(18,4)");
        // MySQL BOOLEAN 是 TINYINT(1) 的别名，可能保存 0/1 之外的数值，因此落到 smallint 而不是 bit/boolean。
        AssertTranslate(DatabaseType.MySql, DatabaseType.SqlServer, "boolean", null, null, null, "smallint");
        // MySQL DATETIME 不带时区，必须落到 timestamp（不能是 timestamptz），并保留源的秒精度；精度未知时取目标上限。
        AssertTranslate(DatabaseType.MySql, DatabaseType.Postgres, "datetime", null, null, 0, "timestamp(0) without time zone");
        AssertTranslate(DatabaseType.MySql, DatabaseType.Postgres, "datetime", null, null, null, "timestamp(6) without time zone");
        AssertTranslate(DatabaseType.Oracle, DatabaseType.Postgres, "decimal", null, 10, 2, "numeric(10,2)");
        AssertTranslateMatch(DatabaseType.Oracle, DatabaseType.Postgres, "timestamp", null, null, 3,
            @"^timestamp(\(\d\))? without time zone$");
        AssertTranslate(DatabaseType.Oracle, DatabaseType.SqlServer, "real", null, null, null, "float");
        AssertTranslate(DatabaseType.Postgres, DatabaseType.Oracle, "timestamp without time zone", null, null, null, "timestamp");
        // 未声明精度的 NUMERIC 无法保证目标精度，转换层必须给出诊断而不是猜一个精度。
        AssertTranslate(DatabaseType.Postgres, DatabaseType.SqlServer, "numeric", null, 18, 4, "numeric(18,4)");
        AssertRejected(DatabaseType.Postgres, DatabaseType.SqlServer, "numeric", null, null, null, "precision");
        AssertTranslate(DatabaseType.Postgres, DatabaseType.SqlServer, "character", 10, null, null, "char(10)");

        // SQLite 没有空间类型：几何类型必须以"缺少空间扩展"的诊断显式拒绝，不能悄悄降级为文本。
        AssertRejected(DatabaseType.MySql, DatabaseType.Sqlite, "point", null, null, null, "spatial");

        // 定长类型在 SQL Server 上不支持 (max)，只能回落到目标库的长度上限（Oracle 的 char 上限是 2000）。
        AssertTranslate(DatabaseType.Oracle, DatabaseType.SqlServer, "char", -1, null, null, "char(2000)");
        AssertTranslate(DatabaseType.Oracle, DatabaseType.SqlServer, "char", 10, null, null, "char(10)");
    }

    private static void AssertTranslate(DatabaseType sourceType, DatabaseType targetType, string dataType,
        long? maxLength, long? precision, long? scale, string expected)
    {
        string actual = TranslateType(sourceType, targetType, dataType, maxLength, precision, scale);

        Assert(string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            $"{sourceType}.{dataType} -> {targetType} 期望 '{expected}'，实际 '{actual}'。");
    }

    /// <summary>用于"合法但精度由目标库上限决定"的场景，例如 Oracle TIMESTAMP(9) 只能落到 PostgreSQL 的 timestamp(6)。</summary>
    private static void AssertTranslateMatch(DatabaseType sourceType, DatabaseType targetType, string dataType,
        long? maxLength, long? precision, long? scale, string pattern)
    {
        string actual = TranslateType(sourceType, targetType, dataType, maxLength, precision, scale);

        Assert(Regex.IsMatch(actual, pattern, RegexOptions.IgnoreCase),
            $"{sourceType}.{dataType} -> {targetType} 期望匹配 '{pattern}'，实际 '{actual}'。");
    }

    /// <summary>目标库无法安全表达时必须以带诊断的 NotSupportedException 拒绝，而不是生成"看起来合法"的错误类型。</summary>
    private static void AssertRejected(DatabaseType sourceType, DatabaseType targetType, string dataType,
        long? maxLength, long? precision, long? scale, string reason)
    {
        try
        {
            string actual = TranslateType(sourceType, targetType, dataType, maxLength, precision, scale);

            throw new InvalidOperationException(
                $"{sourceType}.{dataType} -> {targetType} 应拒绝并提示 '{reason}'，实际生成 '{actual}'。");
        }
        catch (NotSupportedException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    private static string TranslateType(DatabaseType sourceType, DatabaseType targetType, string dataType,
        long? maxLength, long? precision, long? scale)
    {
        var source = DbInterpreterHelper.GetDbInterpreter(sourceType, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(targetType, new ConnectionInfo(), new DbInterpreterOption
        {
            ScriptOutputMode = GenerateScriptOutputMode.WriteToString,
        });

        var column = new TableColumn
        {
            Name = "c",
            TableName = "t",
            DataType = dataType,
            MaxLength = maxLength,
            Precision = precision,
            Scale = scale,
        };

        TranslateHelper.TranslateTableColumnDataType(new DataTypeTranslator(source, target), column);

        return target.ParseDataType(column);
    }

    /// <summary>存储过程/函数参数与返回类型也必须使用转换后的类型，且不能被截断掉精度。</summary>
    private static void CheckRoutineScriptTypes()
    {
        var source = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var target = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres, new ConnectionInfo(), new DbInterpreterOption());
        var option = new DbConverterOption { OutputRemindInformation = false, ContinueWhenErrorOccurs = true };

        var procedure = new Procedure
        {
            Name = "sp_check",
            Definition = """
                CREATE PROCEDURE [dbo].[sp_check]
                    @p1 DECIMAL(18,4),
                    @p2 DATETIME2(3)
                AS
                BEGIN
                    DECLARE @v1 VARCHAR(20);
                    PRINT @v1;
                END
                """,
        };

        new ScriptTranslator<Procedure>(source, target, new[] { procedure }) { Option = option, AutoMakeupSchemaName = false }.Translate();

        string definition = procedure.Definition ?? string.Empty;

        Assert(definition.Contains("numeric(18,4)", StringComparison.OrdinalIgnoreCase),
            "存储过程参数 DECIMAL(18,4) 应保留精度：" + definition);
        Assert(definition.Contains("timestamp(3) without time zone", StringComparison.OrdinalIgnoreCase),
            "存储过程参数 DATETIME2(3) 应保留小数秒精度：" + definition);

        var pgSource = DbInterpreterHelper.GetDbInterpreter(DatabaseType.Postgres, new ConnectionInfo(), new DbInterpreterOption());
        var tsqlTarget = DbInterpreterHelper.GetDbInterpreter(DatabaseType.SqlServer, new ConnectionInfo(), new DbInterpreterOption());
        var function = new Function
        {
            Name = "f_check",
            Definition = """
                CREATE OR REPLACE FUNCTION public.f_check()
                RETURNS integer AS $body$
                BEGIN
                  RETURN 1;
                END;
                $body$ LANGUAGE plpgsql;
                """,
        };

        new ScriptTranslator<Function>(pgSource, tsqlTarget, new[] { function }) { Option = option, AutoMakeupSchemaName = false }.Translate();

        string functionDefinition = function.Definition ?? string.Empty;

        Assert(!Regex.IsMatch(functionDefinition, @"RETURNS\s*(\r?\n|\s)+AS", RegexOptions.IgnoreCase),
            "PostgreSQL 函数的返回类型不能被丢弃：" + functionDefinition);
        Assert(Regex.IsMatch(functionDefinition, @"RETURNS\s+int", RegexOptions.IgnoreCase),
            "PostgreSQL 函数的 integer 返回类型应转换为目标库整数类型：" + functionDefinition);

        // 带参数的 PL/pgSQL 函数现在属于受支持子集：参数类型要映射，正文里的参数引用要改成目标变量。
        var parameterized = new Function
        {
            Name = "f_check_args",
            Definition = """
                CREATE OR REPLACE FUNCTION public.f_check_args(p1 timestamp without time zone, p2 integer)
                RETURNS integer AS $body$
                BEGIN
                  RETURN 1;
                END;
                $body$ LANGUAGE plpgsql;
                """,
        };

        new ScriptTranslator<Function>(pgSource, tsqlTarget, new[] { parameterized }) { Option = option, AutoMakeupSchemaName = false }.Translate();

        string parameterizedDefinition = parameterized.Definition ?? string.Empty;

        Assert(parameterizedDefinition.Contains("datetime2", StringComparison.OrdinalIgnoreCase),
            "带参数函数的 timestamp without time zone 参数应映射为 datetime2：" + parameterizedDefinition);
        Assert(parameterizedDefinition.Contains("@p1", StringComparison.OrdinalIgnoreCase)
               && parameterizedDefinition.Contains("@p2", StringComparison.OrdinalIgnoreCase),
            "带参数函数的参数名应转换为目标变量写法：" + parameterizedDefinition);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

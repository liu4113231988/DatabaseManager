using DatabaseConverter.Model;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using NCalc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    public class DataTypeTranslator : DbObjectTokenTranslator
    {
        private IEnumerable<DataTypeSpecification> sourceDataTypeSpecs;
        private IEnumerable<DataTypeSpecification> targetDataTypeSpecs;

        public DataTypeTranslator(DbInterpreter sourceInterpreter, DbInterpreter targetInterpreter) : base(sourceInterpreter, targetInterpreter)
        {
            this.sourceDataTypeSpecs = DataTypeManager.GetDataTypeSpecifications(this.sourceDbType);
            this.targetDataTypeSpecs = DataTypeManager.GetDataTypeSpecifications(this.targetDbType);            
        }

        public void Translate(DataTypeInfo dataTypeInfo)
        {
            // 同族兼容模式保持类型，不把空映射视为未知类型。
            if (this.sourceDbType == this.targetDbType ||
                (this.sourceDbType is DatabaseType.Postgres or DatabaseType.KingbaseES &&
                 this.targetDbType is DatabaseType.Postgres or DatabaseType.KingbaseES &&
                 string.IsNullOrEmpty(this.Option?.DataTypeMappingFilePath)))
            {
                return;
            }

            this.LoadMappings();

            string originalDataType = dataTypeInfo.DataType;

            DataTypeInfo dti = this.sourceDbInterpreter.GetDataTypeInfo(originalDataType);
            string sourceDataType = this.NormalizeSourceDataTypeName(dti.DataType);

            dataTypeInfo.DataType = sourceDataType;

            DataTypeSpecification sourceDataTypeSpec = this.GetDataTypeSpecification(this.sourceDataTypeSpecs, sourceDataType);

            // SQL Server 默认 datetime2/time/datetimeoffset 精度为 7，小数位不能静默缩到 6。
            if (this.sourceDbType == DatabaseType.SqlServer && this.targetDbType == DatabaseType.Postgres &&
                sourceDataType.Equals("datetimeoffset", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException("datetimeoffset → timestamptz would lose the original stored UTC offset. Migrate the offset separately.");
            }

            if (!string.IsNullOrEmpty(dti.Args) && sourceDataTypeSpec != null)
            {
                if (sourceDataTypeSpec.Args == "scale")
                {
                    dataTypeInfo.Scale = int.Parse(dti.Args, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (sourceDataTypeSpec.Args == "precision,scale")
                {
                    var args = dti.Args.Split(',');
                    if (long.TryParse(args[0], out long precision))
                        dataTypeInfo.Precision ??= precision;
                    if (args.Length > 1 && long.TryParse(args[1], out long scale))
                        dataTypeInfo.Scale ??= scale;
                }
                else if (sourceDataTypeSpec.Args == "length")
                {
                    if (dataTypeInfo.MaxLength == null)
                    {
                        dataTypeInfo.MaxLength = int.Parse(dti.Args);
                    }
                }
            }

            if (this.sourceDbType == DatabaseType.SqlServer && this.targetDbType == DatabaseType.Postgres &&
                (sourceDataType.Equals("datetime2", StringComparison.OrdinalIgnoreCase) ||
                 sourceDataType.Equals("time", StringComparison.OrdinalIgnoreCase)) &&
                (dataTypeInfo.Scale ?? 7) > 6)
            {
                throw new NotSupportedException($"{sourceDataType}(7) → PostgreSQL supports at most 6 fractional digits. Choose an explicit precision of 6 or lower at the source.");
            }

            if (this.sourceDbType == DatabaseType.MySql && this.targetDbType == DatabaseType.Sqlite &&
                DataTypeHelper.IsGeometryType(sourceDataType))
            {
                throw new NotSupportedException($"{sourceDataType} → SQLite requires an explicit spatial extension or a portable geometry serialization with its SRID.");
            }

            if (this.targetDbType == DatabaseType.Sqlite &&
                (sourceDataType.ToLowerInvariant() is "numeric" or "decimal" or "number" or "money" or "smallmoney" or "dec"))
            {
                throw new NotSupportedException($"{sourceDataType} → SQLite NUMERIC affinity cannot guarantee exact decimal values. Export as explicit decimal text or use a target with exact decimals.");
            }

            if (this.sourceDbType == DatabaseType.Postgres && this.targetDbType != DatabaseType.Postgres &&
                sourceDataType.ToLowerInvariant() is ("numeric" or "decimal") &&
                (!dataTypeInfo.Precision.HasValue || dataTypeInfo.Precision <= 0 || dataTypeInfo.Scale < 0 ||
                 dataTypeInfo.Scale > dataTypeInfo.Precision))
            {
                throw new NotSupportedException($"{originalDataType} has no guaranteed exact target precision in {this.targetDbType}.");
            }

            if (this.sourceDbType == DatabaseType.Postgres && sourceDataType.EndsWith("[]", StringComparison.Ordinal))
            {
                throw new NotSupportedException($"{sourceDataType} has no native equivalent in {this.targetDbType}; export the array with an explicit serialization format.");
            }

            DataTypeMapping dataTypeMapping = this.dataTypeMappings.FirstOrDefault(item => item.Source.Type?.ToLower() == dataTypeInfo.DataType?.ToLower()
                 || (item.Source.IsExpression && Regex.IsMatch(dataTypeInfo.DataType, item.Source.Type, RegexOptions.IgnoreCase))
            );

            if (dataTypeMapping != null)
            {
                DataTypeMappingSource sourceMapping = dataTypeMapping.Source;
                DataTypeMappingTarget targetMapping = dataTypeMapping.Target;
                string targetDataType = targetMapping.Type;

                DataTypeSpecification targetDataTypeSpec = this.GetDataTypeSpecification(this.targetDataTypeSpecs, targetDataType);

                if (targetDataTypeSpec == null)
                {
                    throw new Exception($"No type '{targetDataType}' defined for '{targetDbType}'.");
                }

                dataTypeInfo.DataType = targetDataType;

                bool isChar = DataTypeHelper.IsCharType(dataTypeInfo.DataType, this.targetDbType);
                bool isBinary = DataTypeHelper.IsBinaryType(dataTypeInfo.DataType);

                if (isChar || isBinary)
                {
                    bool noLength = false;

                    if (isChar)
                    {
                        if (!string.IsNullOrEmpty(targetMapping.Length))
                        {
                            dataTypeInfo.MaxLength = int.Parse(targetMapping.Length);

                            if (!DataTypeHelper.StartsWithN(sourceDataType) && DataTypeHelper.StartsWithN(targetDataType))
                            {
                                dataTypeInfo.MaxLength *= 2;
                            }
                        }
                        else
                        {
                            if (DataTypeHelper.StartsWithN(sourceDataType) && !DataTypeHelper.StartsWithN(targetDataType))
                            {
                                if (!this.Option?.NcharToDoubleChar == true)
                                {
                                    if (dataTypeInfo.MaxLength > 0 && dataTypeInfo.MaxLength % 2 == 0)
                                    {
                                        dataTypeInfo.MaxLength /= 2;
                                    }
                                }
                            }
                        }
                    }

                    if (dataTypeMapping.Specials != null && dataTypeMapping.Specials.Count > 0)
                    {
                        DataTypeMappingSpecial special = dataTypeMapping.Specials.FirstOrDefault(item => this.IsSpecialMaxLengthMatched(item, dataTypeInfo));

                        if (special != null)
                        {
                            if (!string.IsNullOrEmpty(special.Type))
                            {
                                dataTypeInfo.DataType = special.Type;
                            }

                            if (!string.IsNullOrEmpty(special.TargetMaxLength))
                            {
                                dataTypeInfo.MaxLength = int.Parse(special.TargetMaxLength);
                            }
                            else
                            {
                                noLength = special.NoLength;
                                dataTypeInfo.MaxLength = -1;
                            }
                        }
                    }

                    if (!noLength)
                    {
                        if (dataTypeInfo.MaxLength == -1)
                        {
                            ArgumentRange? sourceLengthRange = DataTypeManager.GetArgumentRange(sourceDataTypeSpec, "length");

                            if (sourceLengthRange.HasValue)
                            {
                                dataTypeInfo.MaxLength = sourceLengthRange.Value.Max;
                            }
                        }
                    }

                    ArgumentRange? targetLengthRange = DataTypeManager.GetArgumentRange(targetDataTypeSpec, "length");

                    if (targetLengthRange.HasValue)
                    {
                        int targetMaxLength = targetLengthRange.Value.Max;

                        if (DataTypeHelper.StartsWithN(targetDataTypeSpec.Name))
                        {
                            targetMaxLength *= 2;
                        }

                        if (dataTypeInfo.MaxLength > targetMaxLength)
                        {
                            if (!string.IsNullOrEmpty(targetMapping.Substitute))
                            {
                                string[] substitutes = targetMapping.Substitute.Split(',');

                                foreach (string substitute in substitutes)
                                {
                                    DataTypeSpecification dataTypeSpec = this.GetDataTypeSpecification(this.targetDataTypeSpecs, substitute.Trim());

                                    if (dataTypeSpec != null)
                                    {
                                        if (string.IsNullOrEmpty(dataTypeSpec.Args))
                                        {
                                            dataTypeInfo.DataType = substitute;
                                            break;
                                        }
                                        else
                                        {
                                            ArgumentRange? range = DataTypeManager.GetArgumentRange(dataTypeSpec, "length");

                                            if (range.HasValue && range.Value.Max >= dataTypeInfo.MaxLength)
                                            {
                                                dataTypeInfo.DataType = substitute;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }

                            // 没有可用的替代类型时，长度回落为目标的显式上限，避免生成 (varchar2(8000))、
                            // char(4000) 这类超出目标库约束、执行即失败的 DDL。
                            DataTypeSpecification finalSpec = this.GetDataTypeSpecification(this.targetDataTypeSpecs, dataTypeInfo.DataType);

                            if (finalSpec != null && !string.IsNullOrEmpty(finalSpec.Args))
                            {
                                ArgumentRange? finalRange = DataTypeManager.GetArgumentRange(finalSpec, "length");

                                if (finalRange.HasValue && finalRange.Value.Max > 0 && dataTypeInfo.MaxLength > finalRange.Value.Max)
                                {
                                    dataTypeInfo.MaxLength = finalRange.Value.Max;

                                    this.FeedbackInfo($"Data type '{sourceDataType}' length {dataTypeInfo.MaxLength} exceeds the maximum length of '{dataTypeInfo.DataType}' in '{this.targetDbType}'. The length has been reduced to {finalRange.Value.Max}.");
                                }
                            }
                        }
                    }
                }
                else
                {
                    if (dataTypeMapping.Specials != null && dataTypeMapping.Specials.Count > 0)
                    {
                        foreach (DataTypeMappingSpecial special in dataTypeMapping.Specials)
                        {
                            string name = special.Name;
                            bool matched = false;

                            if (name == "maxLength")
                            {
                                matched = this.IsSpecialMaxLengthMatched(special, dataTypeInfo);
                            } 
                            else if (name == "precisionScale")
                            {
                                matched = this.IsSpecialPrecisionAndScaleMatched(special, dataTypeInfo);
                            }
                            else if (name.Contains("precision") || name.Contains("scale"))
                            {
                                matched = this.IsSpecialPrecisionOrScaleMatched(special, dataTypeInfo);
                            }                           
                            else if (name == "expression")
                            {
                                matched = this.IsSpecialExpressionMatched(special, originalDataType);
                            }
                            else if (name == "isIdentity")
                            {
                                matched = dataTypeInfo.IsIdentity;
                            }
                            

                            if (matched)
                            {
                                dataTypeInfo.DataType = special.Type;
                            }

                            if (!string.IsNullOrEmpty(special.TargetMaxLength))
                            {
                                dataTypeInfo.MaxLength = int.Parse(special.TargetMaxLength);
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(targetDataTypeSpec.Format))
                    {
                        bool useConfigPrecisionScale = false;

                        if (!string.IsNullOrEmpty(targetMapping.Precision))
                        {
                            dataTypeInfo.Precision = int.Parse(targetMapping.Precision);

                            useConfigPrecisionScale = true;
                        }

                        if (!string.IsNullOrEmpty(targetMapping.Scale))
                        {
                            dataTypeInfo.Scale = int.Parse(targetMapping.Scale);

                            useConfigPrecisionScale = true;
                        }

                        if (!useConfigPrecisionScale)
                        {
                            if (sourceDataTypeSpec?.Args == targetDataTypeSpec.Args)
                            {
                                // 源类型未声明 precision/scale（例如 MySQL 的 DECIMAL、PostgreSQL 的 NUMERIC、
                                // 函数参数中的裸类型），而目标类型要求显式参数时，用目标规范默认值补齐，
                                // 避免生成 decimal(0,0)/numeric(0,0) 这类目标库拒绝的 DDL。
                                this.ApplyRequiredArguments(sourceDataTypeSpec, targetDataTypeSpec, dataTypeInfo);

                                ArgumentRange? precisionRange = DataTypeManager.GetArgumentRange(targetDataTypeSpec, "precision");
                                ArgumentRange? scaleRange = DataTypeManager.GetArgumentRange(targetDataTypeSpec, "scale");

                                if (precisionRange.HasValue && dataTypeInfo.Precision > precisionRange.Value.Max)
                                {
                                    throw new NotSupportedException($"{originalDataType} precision {dataTypeInfo.Precision} exceeds {this.targetDbType} {targetDataType} maximum {precisionRange.Value.Max}.");
                                }

                                if (scaleRange.HasValue && dataTypeInfo.Scale > scaleRange.Value.Max)
                                {
                                    throw new NotSupportedException($"{originalDataType} scale {dataTypeInfo.Scale} exceeds {this.targetDbType} {targetDataType} maximum {scaleRange.Value.Max}.");
                                }

                                if (dataTypeInfo.Precision.HasValue)
                                {
                                    if (dataTypeInfo.DataType.ToLower() == "int")
                                    {
                                        if (dataTypeInfo.Precision.Value > 10)
                                        {
                                            dataTypeInfo.DataType = "bigint";
                                        }
                                    }
                                }
                            }
                            else
                            {
                                string[] defaultValues = targetDataTypeSpec.Default?.Split(',');

                                bool hasDefaultValues = defaultValues != null && defaultValues.Length > 0;

                                string args = targetDataTypeSpec.Args;

                                // 源类型本身没有数值参数（float/real/bit 等）时不套用目标的默认 precision/scale，
                                // 否则会生成 MySQL 的 FLOAT(38,4) 这类按小数位截断取值的类型。
                                if (hasDefaultValues && !string.IsNullOrEmpty(sourceDataTypeSpec.Args))
                                {
                                    if(args == "precision,scale" && defaultValues.Length == 2)
                                    {
                                        dataTypeInfo.Precision = int.Parse(defaultValues[0]);
                                        dataTypeInfo.Scale = int.Parse(defaultValues[1]);
                                    }
                                    else if(args == "scale" && defaultValues.Length == 1)
                                    {
                                        dataTypeInfo.Scale = int.Parse(defaultValues[0]);
                                    }
                                }
                                else
                                {
                                    dataTypeInfo.Precision = default(int?);
                                }
                            }
                        }
                    }
                    else
                    {
                        string format = targetDataTypeSpec.Format;
                        string dataType = format;

                        string[] defaultValues = targetDataTypeSpec.Default?.Split(',');
                        string targetMappingArgs = targetMapping.Args;

                        int i = 0;
                        foreach (DataTypeArgument arg in targetDataTypeSpec.Arugments)
                        {
                            if (arg.Name.ToLower() == "scale")
                            {
                                ArgumentRange? targetScaleRange = DataTypeManager.GetArgumentRange(targetDataTypeSpec, "scale");

                                long scale;

                                if (!string.IsNullOrEmpty(targetMapping.Scale))
                                {
                                    scale = long.Parse(targetMapping.Scale);
                                }
                                else if (dataTypeInfo.Scale.HasValue)
                                {
                                    scale = dataTypeInfo.Scale.Value;
                                }
                                else
                                {
                                    // 源类型未声明精度（如 DATETIME2 / TIME / TIMESTAMP 裸类型）时沿用源规范默认精度，
                                    // 而不是退化为 0，否则会静默丢弃秒以下精度。
                                    scale = GetArgumentDefaults(targetDataTypeSpec).Scale
                                        ?? GetArgumentDefaults(sourceDataTypeSpec).Scale
                                        ?? 0;
                                }

                                if (targetScaleRange.HasValue && scale > targetScaleRange.Value.Max)
                                {
                                    throw new NotSupportedException($"{originalDataType} scale {scale} exceeds {this.targetDbType} {targetDataType} maximum {targetScaleRange.Value.Max}.");
                                }

                                dataTypeInfo.Scale = scale;
                                dataType = dataType.Replace("$scale$", scale.ToString());
                            }
                            else
                            {
                                string defaultValue = defaultValues != null && defaultValues.Length > i ? defaultValues[i] : "";

                                string value = defaultValue;

                                if (targetMapping.Arguments.Any(item => item.Name == arg.Name))
                                {
                                    value = targetMapping.Arguments.FirstOrDefault(item => item.Name == arg.Name).Value;
                                }

                                dataType = dataType.Replace($"${arg.Name}$", value);
                            }

                            i++;
                        }

                        dataTypeInfo.DataType = dataType;
                    }
                }
            }
            else
            {
                throw new NotSupportedException($"No mapping for {this.sourceDbType} type {originalDataType} → {this.targetDbType}.");
            }
        }

        /// <summary>
        /// PostgreSQL 的类型别名（varchar、int4、float8、bool、timestamptz 等）在源 SQL 正文里很常见，
        /// 而规范配置与映射文件按规范名登记。这里先归一化，避免 "No mapping for Postgres type varchar"。
        /// </summary>
        private string NormalizeSourceDataTypeName(string dataType)
        {
            if (this.sourceDbType is not (DatabaseType.Postgres or DatabaseType.KingbaseES) || string.IsNullOrWhiteSpace(dataType))
            {
                return dataType;
            }

            string name = dataType.Trim();
            string suffix = string.Empty;

            if (name.EndsWith("[]", StringComparison.Ordinal))
            {
                suffix = "[]";
                name = name.Substring(0, name.Length - suffix.Length).Trim();
            }

            string mapped = name.ToLowerInvariant() switch
            {
                "varchar" => "character varying",
                "int" or "int4" => "integer",
                "int2" => "smallint",
                "int8" => "bigint",
                "float4" => "real",
                "float8" => "double precision",
                "bool" => "boolean",
                "decimal" => "numeric",
                "timestamptz" => "timestamp with time zone",
                "timetz" => "time with time zone",
                _ => null
            };

            return mapped == null ? dataType : mapped + suffix;
        }

        /// <summary>
        /// 目标类型的参数是否为必填（规范中未标记 optional）。只有必填类型才需要为主缺失的参数补默认值，
        /// 例如 PostgreSQL 的 NUMERIC、Oracle 的 NUMBER 允许省略参数，保持省略语义更贴近源库。
        /// </summary>
        private void ApplyRequiredArguments(DataTypeSpecification sourceSpec, DataTypeSpecification targetSpec, DataTypeInfo dataTypeInfo)
        {
            if (targetSpec == null || targetSpec.Optional || string.IsNullOrEmpty(targetSpec.Args))
            {
                return;
            }

            bool needsPrecision = targetSpec.Args.Contains("precision");
            bool needsScale = targetSpec.Args.Contains("scale");

            if (!needsPrecision && !needsScale)
            {
                return;
            }

            (long? Precision, long? Scale) targetDefaults = GetArgumentDefaults(targetSpec);
            (long? Precision, long? Scale) sourceDefaults = GetArgumentDefaults(sourceSpec);

            if (needsPrecision && !dataTypeInfo.Precision.HasValue)
            {
                dataTypeInfo.Precision = targetDefaults.Precision ?? sourceDefaults.Precision;
            }

            if (needsScale && !dataTypeInfo.Scale.HasValue)
            {
                dataTypeInfo.Scale = targetDefaults.Scale ?? sourceDefaults.Scale;
            }
        }

        /// <summary>解析类型规范 default 属性声明的参数默认值，例如 "38,4"、"7"。</summary>
        private static (long? Precision, long? Scale) GetArgumentDefaults(DataTypeSpecification spec)
        {
            if (spec == null || string.IsNullOrEmpty(spec.Default) || string.IsNullOrEmpty(spec.Args))
            {
                return (null, null);
            }

            string[] defaults = spec.Default.Split(',');

            switch (spec.Args.Trim().ToLower())
            {
                case "precision,scale" when defaults.Length == 2:
                    return (ToLong(defaults[0]), ToLong(defaults[1]));
                case "precision" when defaults.Length == 1:
                    return (ToLong(defaults[0]), null);
                case "scale" when defaults.Length == 1:
                    return (null, ToLong(defaults[0]));
                default:
                    return (null, null);
            }
        }

        private static long? ToLong(string value)
        {
            return long.TryParse(value?.Trim(), out long result) ? result : null;
        }

        private DataTypeSpecification GetDataTypeSpecification(IEnumerable<DataTypeSpecification> dataTypeSpecifications, string dataType)
        {
            Regex regex = new Regex(@"([(][^(^)]+[)])", RegexOptions.IgnoreCase);

            if (regex.IsMatch(dataType))
            {
                MatchCollection matches = regex.Matches(dataType);

                foreach (Match match in matches)
                {
                    dataType = regex.Replace(dataType, "");
                }
            }

            return dataTypeSpecifications.FirstOrDefault(item => item.Name.ToLower() == dataType.ToLower().Trim());
        }

        private bool IsSpecialMaxLengthMatched(DataTypeMappingSpecial special, DataTypeInfo dataTypeInfo)
        {
            string value = special.Value;

            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            if (value == dataTypeInfo.MaxLength?.ToString())
            {
                return true;
            }
            else if (dataTypeInfo.MaxLength.HasValue && (value.StartsWith(">") || value.StartsWith("<")))
            {
                Expression exp = new Expression($"{dataTypeInfo.MaxLength}{value}");

                if (!exp.HasErrors())
                {
                    object result = exp.Evaluate();

                    return result != null && result.GetType() == typeof(Boolean) && (bool)result == true;
                }
            }

            return false;
        }

        private bool IsSpecialPrecisionOrScaleMatched(DataTypeMappingSpecial special, DataTypeInfo dataTypeInfo)
        {
            // 精度与标度都未知时（例如 Oracle 的裸 NUMBER、PostgreSQL 的裸 NUMERIC），
            // 不能按 scale=0 处理，否则会把可带小数的类型误判成整数类型。
            if (!dataTypeInfo.Precision.HasValue && !dataTypeInfo.Scale.HasValue)
            {
                return false;
            }

            string[] names = special.Name.Split(',');
            string[] values = special.Value.Split(',');

            string precision = null;
            string scale = null;

            int i = 0;
            foreach (string name in names)
            {
                if (name == "precision")
                {
                    precision = values[i];
                }
                else if (name == "scale")
                {
                    scale = values[i];
                }

                i++;
            }

            if (!string.IsNullOrEmpty(precision) && !string.IsNullOrEmpty(scale))
            {
                return this.IsValueEqual(precision, dataTypeInfo.Precision) && this.IsValueEqual(scale, dataTypeInfo.Scale);
            }
            else if (!string.IsNullOrEmpty(precision) && string.IsNullOrEmpty(scale))
            {
                return this.IsValueEqual(precision, dataTypeInfo.Precision);
            }
            else if (string.IsNullOrEmpty(precision) && !string.IsNullOrEmpty(scale))
            {
                return this.IsValueEqual(scale, dataTypeInfo.Scale);
            }
            return false;
        }

        private bool IsSpecialPrecisionAndScaleMatched(DataTypeMappingSpecial special, DataTypeInfo dataTypeInfo)
        {
            string precision = special.Precision;
            string scale = special.Scale;

            
            if((precision == "isNullOrZero" && this.IsNullOrZero(dataTypeInfo.Precision))
               &&(scale == "isNullOrZero" && this.IsNullOrZero(dataTypeInfo.Scale)))
            {
                return true;
            }

            return false;
        }

        private bool IsNullOrZero(long? value)
        {
            return value == null || value == 0;
        }

        private bool IsValueEqual(string value1, long? value2)
        {
            string v2 = value2?.ToString();
            if (value1 == v2)
            {
                return true;
            }
            else if (value1 == "0" && (v2 is null || v2 == ""))
            {
                return true;
            }

            return false;
        }

        private bool IsSpecialExpressionMatched(DataTypeMappingSpecial special, string dataType)
        {
            string value = special.Value;

            if (Regex.IsMatch(dataType, value, RegexOptions.IgnoreCase))
            {
                return true;
            }

            return false;
        }
    }
}

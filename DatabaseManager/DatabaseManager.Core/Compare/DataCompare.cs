using DatabaseConverter.Core;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.Core.Model;
using DatabaseManager.FileUtility;
using DatabaseManager.FileUtility.Model;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseManager.Core
{
    public class DataCompare
    {
        private DbInterpreter sourceDbInterpreter;
        private DbInterpreter targetDbInterpreter;
        private SchemaInfo schemaInfo;
        private DataCompareOption option;
        private IObserver<FeedbackInfo> observer;

        public const string DifferentDataSourceColumnNameSuffix = "__source";
        public const string DifferentDataTargetColumnNameSuffix = "__target";


        public DataCompare(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, SchemaInfo schemaInfo, DataCompareOption option = null)
        {
            this.sourceDbInterpreter = sourceDbInterpreter;
            this.targetDbInterpreter = targetDbInterpreter;
            this.schemaInfo = schemaInfo;

            if (option == null)
            {
                option = new DataCompareOption();
            }

            this.option = option;
        }

        public async Task<DataCompareResult> Compare(CancellationToken cancellationToken)
        {
            DataCompareResult result = new DataCompareResult();

            var selectedTables = this.schemaInfo.Tables.ToArray();
            var tableNames = selectedTables.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            SchemaInfoFilter sourceFilter = new SchemaInfoFilter() { DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column | DatabaseObjectType.PrimaryKey, TableNames = tableNames };
            SchemaInfoFilter targetFilter = new SchemaInfoFilter() { DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.Column | DatabaseObjectType.PrimaryKey, TableNames = tableNames };

            var sourceSchemaInfo = await this.sourceDbInterpreter.GetSchemaInfoAsync(sourceFilter);
            var targetSchemaInfo = await this.targetDbInterpreter.GetSchemaInfoAsync(targetFilter);

            using (var sourceConnection = this.sourceDbInterpreter.CreateConnection())
            {
                using (var targetConnnection = this.targetDbInterpreter.CreateConnection())
                {
                    int count = 0;
                    int tableCount = selectedTables.Length;

                    foreach (var selectedTable in selectedTables)
                    {
                        string tableName = selectedTable.Name;
                        count++;

                        cancellationToken.ThrowIfCancellationRequested();

                        this.Feedback($@"Begin to process table ""{tableName}""({count}/{tableCount}).");

                        Table sourceTable = FindTable(sourceSchemaInfo.Tables, selectedTable, requireSelectedSchema: true);
                        Table targetTable = FindTable(targetSchemaInfo.Tables, selectedTable, requireSelectedSchema: false);

                        if (sourceTable == null || targetTable == null)
                        {
                            const string error = "源表或目标表不存在，或同名表存在 Schema 歧义，无法比较。";
                            this.Feedback($"Table \"{tableName}\" is missing or ambiguous in source or target, skipped.");
                            result.Details.Add(new DataCompareResultDetail
                            {
                                Order = count,
                                RequestedTableName = tableName,
                                SourceTable = sourceTable,
                                TargetTable = targetTable,
                                ComparisonError = error,
                            });
                            continue;
                        }

                        {
                            long sourceRecordCount = await this.sourceDbInterpreter.GetTableRecordCountAsync(sourceConnection, sourceTable);
                            long targetRecordCount = await this.targetDbInterpreter.GetTableRecordCountAsync(targetConnnection, targetTable);

                            this.Feedback($@"Table ""{tableName} has {sourceRecordCount} records.");

                            DataCompareResultDetail resultDetail = new DataCompareResultDetail { Order = count, SourceTable = sourceTable, TargetTable = targetTable, SourceTableRecordCount = sourceRecordCount, TargetTableRecordCount = targetRecordCount };

                            result.Details.Add(resultDetail);

                            var sourcePrimaryKey = sourceSchemaInfo.TablePrimaryKeys.FirstOrDefault(item => SameRelation(item.TableName, item.Schema, sourceTable));

                            var targetPrimaryKey = targetSchemaInfo.TablePrimaryKeys.FirstOrDefault(item => SameRelation(item.TableName, item.Schema, targetTable));

                            if (sourcePrimaryKey == null || targetPrimaryKey == null)
                            {
                                resultDetail.ComparisonError = sourcePrimaryKey == null && targetPrimaryKey == null
                                    ? "源表和目标表都没有主键，无法安全比较。"
                                    : sourcePrimaryKey == null ? "源表没有主键，无法安全比较。" : "目标表没有主键，无法安全比较。";
                            }
                            else if (!this.IsPrimaryKeyColumnsAreEqual(sourcePrimaryKey.Columns, targetPrimaryKey.Columns))
                            {
                                resultDetail.ComparisonError = "源表与目标表的主键列或顺序不一致，无法按同一键比较。";
                            }
                            else
                            {
                                var primaryKeyColumns = sourcePrimaryKey.Columns;
                                int primaryKeyColumnsCount = primaryKeyColumns.Count;

                                var sourceTableColumns = sourceSchemaInfo.TableColumns.Where(item => SameRelation(item.TableName, item.Schema, sourceTable)).ToList();
                                var targetTableColumns = targetSchemaInfo.TableColumns.Where(item => SameRelation(item.TableName, item.Schema, targetTable)).ToList();

                                resultDetail.SourceTableColumns = sourceTableColumns;
                                resultDetail.TargetTableColumns = targetTableColumns;

                                var keyColumns = sourceTableColumns.Where(item => primaryKeyColumns.Any(t => t.ColumnName == item.Name)).ToList();

                                resultDetail.KeyColumns = keyColumns;

                                var sameTableColumns = targetTableColumns.Where(item => sourceTableColumns.Any(s => s.Name == item.Name)).ToList();

                                resultDetail.SameTableColumns = sameTableColumns;

                                string strColumnNames = string.Join(",", this.sourceDbInterpreter.GetQuotedColumnNames(keyColumns));
                                string orderColumns = strColumnNames;

                                string sourcePrimaryKeySql = $"select {strColumnNames} from {this.sourceDbInterpreter.GetQuotedDbObjectNameWithSchema(sourceTable)} order by {orderColumns}";
                                string targetKeyColumnNames = string.Join(",", this.targetDbInterpreter.GetQuotedColumnNames(keyColumns));
                                string targetPrimaryKeySql = $"select {targetKeyColumnNames} from {this.targetDbInterpreter.GetQuotedDbObjectNameWithSchema(targetTable)} order by {targetKeyColumnNames}";

                                DataTable sourcePrimaryKeyDataTable = await this.sourceDbInterpreter.GetDataTableAsync(sourceConnection, sourcePrimaryKeySql, cancellationToken);
                                DataTable targetPrimaryKeyDataTable = await this.targetDbInterpreter.GetDataTableAsync(targetConnnection, targetPrimaryKeySql, cancellationToken);

                                var groupedPrimaryKeyRows = this.GetGroupedDataRows(sourcePrimaryKeyDataTable.Rows.Cast<DataRow>().ToList(), targetPrimaryKeyDataTable.Rows.Cast<DataRow>().ToList());

                                DataCompareDisplayMode displayMode = this.option.DisplayMode;

                                if (displayMode.HasFlag(DataCompareDisplayMode.OnlyInSource) && groupedPrimaryKeyRows.ContainsKey(DataCompareDisplayMode.OnlyInSource))
                                {
                                    resultDetail.OnlyInSourceKeyRows = groupedPrimaryKeyRows[DataCompareDisplayMode.OnlyInSource];
                                }

                                if (displayMode.HasFlag(DataCompareDisplayMode.OnlyInTarget) && groupedPrimaryKeyRows.ContainsKey(DataCompareDisplayMode.OnlyInTarget))
                                {
                                    resultDetail.OnlyInTargetKeyRows = groupedPrimaryKeyRows[DataCompareDisplayMode.OnlyInTarget];
                                }

                                if ((displayMode.HasFlag(DataCompareDisplayMode.Different) || displayMode.HasFlag(DataCompareDisplayMode.Indentical)) && groupedPrimaryKeyRows.ContainsKey(DataCompareDisplayMode.Indentical))
                                {
                                    var sameKeyDataRows = groupedPrimaryKeyRows[DataCompareDisplayMode.Indentical];

                                    int total = sameKeyDataRows.Count;
                                    int pageSize = primaryKeyColumnsCount == 1 ? 500 : 100;
                                    int pageCount = total % pageSize == 0 ? total / pageSize : total / pageSize + 1;

                                    long recordsCount = 0;

                                    for (int i = 1; i <= pageCount; i++)
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();

                                        var startEndRowNumber = PaginationHelper.GetStartEndRowNumber(i, pageSize);

                                        long starRowNumber = startEndRowNumber.StartRowNumber;
                                        long endRowNumber = startEndRowNumber.EndRowNumber;

                                        if (endRowNumber > total)
                                        {
                                            endRowNumber = total;
                                        }

                                        recordsCount += endRowNumber - starRowNumber + 1;

                                        this.Feedback($@"({count}/{tableCount})Reading table ""{tableName}"" {recordsCount}/{total} records.");

                                        List<DataRow> keyRows = sameKeyDataRows.Skip((int)(starRowNumber - 1)).Take((int)(endRowNumber - starRowNumber + 1)).ToList();

                                        string sourceWhereCondition = GetKeyColumnWhereCondition(this.sourceDbInterpreter, keyRows, keyColumns);
                                        string targetWhereCondition = GetKeyColumnWhereCondition(this.targetDbInterpreter, keyRows, keyColumns, targetTableColumns);

                                        DataTable sourceDataTable = await this.sourceDbInterpreter.GetPagedDataTableAsync(sourceConnection, sourceTable, sameTableColumns, null, pageSize, 1, cancellationToken, sourceWhereCondition);

                                        DataTable targetDataTable = await this.targetDbInterpreter.GetPagedDataTableAsync(targetConnnection, targetTable, sameTableColumns, null, pageSize, 1, cancellationToken, targetWhereCondition);

                                        (List<DataRow> SameKeyRows, List<DataRow> DifferentKeyRows) res = this.CompareDataTable(sourceDataTable, targetDataTable, keyRows, sameTableColumns, keyColumns);

                                        if (res.SameKeyRows.Count > 0)
                                        {
                                            resultDetail.IdenticalKeyRows.AddRange(res.SameKeyRows);
                                        }

                                        if (res.DifferentKeyRows.Count > 0)
                                        {
                                            resultDetail.DifferentKeyRows.AddRange(res.DifferentKeyRows);
                                        }
                                    }
                                }
                            }
                        }

                        this.Feedback($@"End process table ""{tableName}""({count}/{tableCount}).");
                    }
                }
            }

            return result;
        }

        private static bool SameRelation(string name, string schema, Table table)
            => string.Equals(name, table.Name, StringComparison.OrdinalIgnoreCase)
               && (string.IsNullOrEmpty(table.Schema) || string.IsNullOrEmpty(schema)
                   || string.Equals(schema, table.Schema, StringComparison.OrdinalIgnoreCase));

        private static Table FindTable(List<Table> tables, Table selected, bool requireSelectedSchema)
        {
            var candidates = tables.Where(item => string.Equals(item.Name, selected.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0)
                return null;

            var exact = candidates.FirstOrDefault(item => string.Equals(item.Schema, selected.Schema, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;

            if (requireSelectedSchema && !string.IsNullOrEmpty(selected.Schema))
                return null;

            // 即使源端未显式指定 Schema，目标存在多个同名表时也不能任取一个。
            return candidates.Count == 1 ? candidates[0] : null;
        }

        private (List<DataRow> SameKeyRows, List<DataRow> DifferentKeyRows) CompareDataTable(DataTable sourceDataTable, DataTable targetDatatable, List<DataRow> keyRows, List<TableColumn> columns, List<TableColumn> keyColumns)
        {
            var sameKeyRows = new List<DataRow>();
            var differentKeyRows = new List<DataRow>();

            foreach (DataRow keyRow in keyRows)
            {
                DataRow sourceRow = FindRowByKey(sourceDataTable, keyRow, keyColumns);
                DataRow targetRow = FindRowByKey(targetDatatable, keyRow, keyColumns);
                if (sourceRow == null || targetRow == null)
                {
                    differentKeyRows.Add(keyRow);
                    continue;
                }

                bool identical = columns.All(column =>
                {
                    if (!sourceRow.Table.Columns.Contains(column.Name) || !targetRow.Table.Columns.Contains(column.Name))
                        return true;
                    return ValuesEqual(sourceRow[column.Name], targetRow[column.Name]);
                });

                if (identical)
                    sameKeyRows.Add(keyRow);
                else
                    differentKeyRows.Add(keyRow);
            }

            return (sameKeyRows, differentKeyRows);
        }

        private static bool KeyValuesEqual(DataRow left, DataRow right, List<TableColumn> keyColumns)
        {
            foreach (var column in keyColumns)
            {
                object leftValue = left.Table.Columns.Contains(column.Name) ? left[column.Name] : null;
                object rightValue = right.Table.Columns.Contains(column.Name) ? right[column.Name] : null;
                if (!ValuesEqual(leftValue, rightValue))
                    return false;
            }

            return true;
        }

        private static bool IsNumericType(Type type)
        {
            return Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
                or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64
                or TypeCode.Decimal or TypeCode.Double or TypeCode.Single;
        }

        public static string GetKeyColumnWhereCondition(DbInterpreter dbInterpreter, List<DataRow> keyRows,
            List<TableColumn> columns, List<TableColumn> valueColumns = null)
        {
            if (keyRows == null || keyRows.Count == 0)
                return string.Empty;

            foreach (DataRow row in keyRows)
            {
                foreach (var keyColumn in columns)
                {
                    object value = row.Table.Columns.Contains(keyColumn.Name) ? row[keyColumn.Name] : null;
                    if (value == null || value == DBNull.Value)
                        throw new InvalidOperationException("含 NULL 的主键无法唯一标识一行，已停止生成数据定位条件；请先修正源/目标数据。");
                }
            }

            var scriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(dbInterpreter);
            TableColumn ResolveColumn(string name)
                => valueColumns?.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                   ?? columns.First(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            string QuoteColumn(string name)
                => dbInterpreter.GetQuotedString(ResolveColumn(name).Name);

            string FormatValue(TableColumn column, object rawValue)
            {
                if (rawValue == null || rawValue == DBNull.Value)
                    return "NULL";
                object parsed = scriptGenerator.ParseValue(column, rawValue, true);
                if (parsed is string text && text == "NULL")
                    return "NULL";
                return FormatScriptValue(dbInterpreter, column, parsed);
            }

            string BuildPredicate(DataRow row, TableColumn column)
            {
                object value = row.Table.Columns.Contains(column.Name) ? row[column.Name] : null;
                string quotedColumn = QuoteColumn(column.Name);
                return $"{quotedColumn} = {FormatValue(ResolveColumn(column.Name), value)}";
            }

            if (columns.Count == 1)
            {
                var column = columns[0];
                var predicates = keyRows.Select(row =>
                {
                    object value = row.Table.Columns.Contains(column.Name) ? row[column.Name] : null;
                    return $"{QuoteColumn(column.Name)} = {FormatValue(ResolveColumn(column.Name), value)}";
                });

                return $"where ({string.Join(" or ", predicates)})";
            }

            var rowConditions = keyRows.Select(row =>
                $"({string.Join(" and ", columns.Select(column => BuildPredicate(row, column)))})");

            return $"where ({string.Join(" or ", rowConditions)})";
        }

        private bool IsPrimaryKeyColumnsAreEqual(List<IndexColumn> indexColumns1, List<IndexColumn> indexColumns2)
        {
            return indexColumns1.Count == indexColumns2.Count && indexColumns1.All(item => indexColumns2.Any(t => t.ColumnName == item.ColumnName));
        }

        private Dictionary<DataCompareDisplayMode, List<DataRow>> GetGroupedDataRows(List<DataRow> rows1, List<DataRow> rows2)
        {
            Dictionary<DataCompareDisplayMode, List<DataRow>> dict = new Dictionary<DataCompareDisplayMode, List<DataRow>>();

            DataCompareDisplayMode displayMode = this.option.DisplayMode;

            var matchedTargetRows = new HashSet<DataRow>();
            var sameRows = new List<DataRow>();
            var onlyInSourceRows = new List<DataRow>();
            var onlyInTargetRows = new List<DataRow>();

            foreach (DataRow sourceRow in rows1)
            {
                DataRow targetRow = rows2.FirstOrDefault(item => !matchedTargetRows.Contains(item)
                    && KeyValuesEqual(sourceRow, item, sourceRow.Table.Columns.Cast<DataColumn>()
                        .Select(column => new TableColumn { Name = column.ColumnName }).ToList()));

                if (targetRow == null)
                {
                    onlyInSourceRows.Add(sourceRow);
                }
                else
                {
                    matchedTargetRows.Add(targetRow);
                    sameRows.Add(sourceRow);
                }
            }

            onlyInTargetRows.AddRange(rows2.Where(item => !matchedTargetRows.Contains(item)));

            if (displayMode.HasFlag(DataCompareDisplayMode.Different) || displayMode.HasFlag(DataCompareDisplayMode.Indentical))
            {
                if (sameRows.Count > 0)
                    dict.Add(DataCompareDisplayMode.Indentical, sameRows);
            }

            if (displayMode.HasFlag(DataCompareDisplayMode.OnlyInSource) && onlyInSourceRows.Count > 0)
                dict.Add(DataCompareDisplayMode.OnlyInSource, onlyInSourceRows);

            if (displayMode.HasFlag(DataCompareDisplayMode.OnlyInTarget) && onlyInTargetRows.Count > 0)
                dict.Add(DataCompareDisplayMode.OnlyInTarget, onlyInTargetRows);

            return dict;
        }

        public static List<DataRow> GetPagedKeyRows(List<DataRow> rows, int pageSize, long pageNumber)
        {
            int total = rows.Count;
            int pageCount = total % pageSize == 0 ? total / pageSize : total / pageSize + 1;

            var startEndRowNumber = PaginationHelper.GetStartEndRowNumber(pageNumber, pageSize);

            long starRowNumber = startEndRowNumber.StartRowNumber;
            long endRowNumber = startEndRowNumber.EndRowNumber;

            if (endRowNumber > total)
            {
                endRowNumber = total;
            }

            List<DataRow> pagedKeyRows = rows.Skip((int)(starRowNumber - 1)).Take((int)(endRowNumber - starRowNumber + 1)).ToList();

            return pagedKeyRows;
        }

        public static async Task<(DataTable Data, Dictionary<int, List<DataCompareValueInfo>> ValueInfos)> GetDifferentData(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, DataCompareResultDetail detail, int pageSize, long pageNumber, CancellationToken cancellationToken = default)
        {
            Dictionary<int, List<DataCompareValueInfo>> dictValueInfos = new Dictionary<int, List<DataCompareValueInfo>>();

            var rows = detail.DifferentKeyRows;

            var pagedKeyRows = GetPagedKeyRows(rows, pageSize, pageNumber);

            string sourceWhere = GetKeyColumnWhereCondition(sourceDbInterpreter, pagedKeyRows, detail.KeyColumns);
            string targetWhere = GetKeyColumnWhereCondition(targetDbInterpreter, pagedKeyRows, detail.KeyColumns, detail.TargetTableColumns);

            string sourceOrderColumns = sourceDbInterpreter.GetQuotedColumnNames(detail.KeyColumns);
            string targetOrderColumns = targetDbInterpreter.GetQuotedColumnNames(detail.KeyColumns);

            using var sourceConnection = sourceDbInterpreter.CreateConnection();
            using var targetConnection = targetDbInterpreter.CreateConnection();
            DataTable sourceDataTable = await sourceDbInterpreter.GetPagedDataTableAsync(sourceConnection, detail.SourceTable, detail.SameTableColumns, sourceOrderColumns, pageSize, 1, cancellationToken, sourceWhere);
            DataTable targetDataTable = await targetDbInterpreter.GetPagedDataTableAsync(targetConnection, detail.TargetTable, detail.SameTableColumns, targetOrderColumns, pageSize, 1, cancellationToken, targetWhere);

            var differentRows = new List<DataCompareDifferentRow>();
            var dataTable = new DataTable();

            foreach (DataRow keyRow in pagedKeyRows)
            {
                DataRow sourceRow = FindRowByKey(sourceDataTable, keyRow, detail.KeyColumns);
                DataRow targetRow = FindRowByKey(targetDataTable, keyRow, detail.KeyColumns);
                if (sourceRow == null || targetRow == null)
                    continue;

                var dict = new Dictionary<string, (object, object)>();

                foreach (var column in detail.SameTableColumns.Where(item => !detail.KeyColumns.Any(t => t.Name == item.Name)))
                {
                    string columnName = column.Name;
                    object sourceValue = sourceRow[columnName];
                    object targetValue = targetRow[columnName];

                    if (!ValuesEqual(sourceValue, targetValue))
                        dict.Add(columnName, (sourceValue, targetValue));
                }

                if (dict.Count > 0)
                    differentRows.Add(new DataCompareDifferentRow { RowIndex = sourceDataTable.Rows.IndexOf(sourceRow), KeyRow = keyRow, Details = dict });
            }

            foreach (var column in detail.KeyColumns)
            {
                dataTable.Columns.Add(new DataColumn() { ColumnName = column.Name });
            }

            var diffColumnNames = differentRows.SelectMany(item => item.Details.Select(t => t.Key)).Distinct();

            foreach (var name in diffColumnNames)
            {
                string columnName = name + DifferentDataSourceColumnNameSuffix;

                dataTable.Columns.Add(new DataColumn() { ColumnName = columnName });
                dataTable.Columns.Add(new DataColumn() { ColumnName = name + DifferentDataTargetColumnNameSuffix });
            }

            foreach (var row in differentRows)
            {
                int rowIndex = row.RowIndex;

                List<DataCompareValueInfo> valueInfos = new List<DataCompareValueInfo>();

                DataRow keyRow = row.KeyRow;

                DataRow dataRow = dataTable.NewRow();

                foreach (var keyColumn in detail.KeyColumns)
                {
                    valueInfos.Add(new DataCompareValueInfo() { Value = keyRow[keyColumn.Name] });
                }

                for (int i = detail.KeyColumns.Count; i < dataTable.Columns.Count; i++)
                {
                    string columnName = dataTable.Columns[i].ColumnName;
                    string originalColumnName = columnName;

                    if (columnName.EndsWith(DifferentDataSourceColumnNameSuffix))
                    {
                        originalColumnName = columnName.Replace(DifferentDataSourceColumnNameSuffix, "");
                    }
                    else if (columnName.EndsWith(DifferentDataTargetColumnNameSuffix))
                    {
                        originalColumnName = columnName.Replace(DifferentDataTargetColumnNameSuffix, "");
                    }

                    if (row.Details.ContainsKey(originalColumnName))
                    {
                        var v = row.Details[originalColumnName];

                        if (columnName.EndsWith(DifferentDataSourceColumnNameSuffix))
                        {
                            valueInfos.Add(new DataCompareValueInfo() { Value = v.Item1, IsDifferent = true });
                        }
                        else if (columnName.EndsWith(DifferentDataTargetColumnNameSuffix))
                        {
                            valueInfos.Add(new DataCompareValueInfo() { Value = v.Item2, IsDifferent = true });
                        }
                    }
                    else
                    {
                        valueInfos.Add(new DataCompareValueInfo() { Value = sourceDataTable.Rows[rowIndex][originalColumnName] });
                    }
                }

                for (int i = 0; i < dataTable.Columns.Count; i++)
                {
                    DataCompareValueInfo valueInfo = valueInfos[i];

                    dataRow[i] = valueInfo.Value;
                }

                dataTable.Rows.Add(dataRow);

                dictValueInfos.Add(rowIndex, valueInfos);
            }

            return (dataTable, dictValueInfos);
        }

        public static string GetDifferentDataColumnDisplayText(string columnName)
        {
            if (columnName.EndsWith(DifferentDataSourceColumnNameSuffix))
            {
                return columnName.Replace(DifferentDataSourceColumnNameSuffix, "") + "→";
            }
            else if (columnName.EndsWith(DifferentDataTargetColumnNameSuffix))
            {
                return "→" + columnName.Replace(DifferentDataTargetColumnNameSuffix, "");
            }

            return columnName;
        }

        public async Task<string> GenerateScripts(List<DataCompareResultDetail> details, CancellationToken cancellationToken)
        {
            StringBuilder sb = new StringBuilder();

            int pageSize = 100;

            int tableCount = 0;
            int tablesTotalCount = details.Count;

            foreach (var detail in details)
            {
                tableCount++;

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (detail.OnlyInTargetCount > 0)
                {
                    sb.AppendLine(await this.GetOnlyInTargetDeleteSql(detail, pageSize, cancellationToken));
                }

                if (detail.DifferentCount > 0)
                {
                    sb.AppendLine();

                    sb.AppendLine(await this.GetDifferentUpdateSql(detail, pageSize, cancellationToken));
                }

                if (detail.OnlyInSourceCount > 0)
                {
                    sb.AppendLine();

                    this.Feedback($@"({tableCount}/{tablesTotalCount})Begin to generate INSERT sql for table ""{detail.SourceTable.Name}""...");

                    int total = detail.OnlyInSourceCount;
                    long pageCount = PaginationHelper.GetPageCount(total, pageSize);

                    this.sourceDbInterpreter.Option.ScriptOutputMode = GenerateScriptOutputMode.WriteToString;

                    DbScriptGenerator targetScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(this.targetDbInterpreter);

                    using (var sourceConnection = this.sourceDbInterpreter.CreateConnection())
                    {
                        int recordCount = 0;

                        for (int i = 1; i <= pageCount; i++)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                break;
                            }

                            recordCount += (int)(i < pageCount ? pageSize : (total - (pageCount - 1) * pageSize));

                            this.Feedback($@"({tableCount}/{tablesTotalCount})Generating INSERT sql for table ""{detail.SourceTable.Name}"" ({recordCount}/{total})...");

                            var pagedKeyRows = GetPagedKeyRows(detail.OnlyInSourceKeyRows, pageSize, i);

                            string whereCondition = DataCompare.GetKeyColumnWhereCondition(this.sourceDbInterpreter, pagedKeyRows, detail.KeyColumns);

                            DataTable sourceDataTable = await this.sourceDbInterpreter.GetPagedDataTableAsync(sourceConnection, detail.SourceTable, detail.SourceTableColumns, null, pageSize, 1, cancellationToken, whereCondition);

                            // 只插入双方共有且目标可写的列；值格式化与引用符必须使用目标方言。
                            var writableTargetColumns = detail.TargetTableColumns
                                .Where(targetColumn => detail.SameTableColumns.Any(sourceColumn =>
                                    string.Equals(sourceColumn.Name, targetColumn.Name, StringComparison.OrdinalIgnoreCase))
                                    && !targetColumn.IsComputed)
                                .ToList();
                            var rows = this.sourceDbInterpreter.ConvertDataTableToDictionaryList(sourceDataTable, detail.SourceTableColumns);
                            foreach (var row in rows)
                            {
                                var keys = row.Keys.ToList();
                                foreach (var key in keys)
                                {
                                    var matchingColumn = writableTargetColumns.FirstOrDefault(column => string.Equals(column.Name, key, StringComparison.OrdinalIgnoreCase));
                                    if (matchingColumn == null)
                                        row.Remove(key);
                                    else if (!string.Equals(matchingColumn.Name, key, StringComparison.Ordinal))
                                    {
                                        row[matchingColumn.Name] = row[key];
                                        row.Remove(key);
                                    }
                                }
                            }

                            targetScriptGenerator.AppendDataScripts(sb, detail.TargetTable, writableTargetColumns, new Dictionary<long, List<Dictionary<string, object>>>() { { 1, rows } });

                            sb.AppendLine();
                        }
                    }

                    this.Feedback($@"End generate INSERT sql for table ""{detail.SourceTable.Name}"".");
                }
            }

            return sb.ToString().Trim();
        }

        private async Task<string> GetOnlyInTargetDeleteSql(DataCompareResultDetail detail, int pageSize, CancellationToken cancellationToken)
        {
            StringBuilder sb = new StringBuilder();

            this.Feedback($@"Begin to generate DELETE sql for table ""{detail.TargetTable.Name}""...");

            int total = detail.OnlyInTargetCount;
            long pageCount = PaginationHelper.GetPageCount(total, pageSize);
            var beforeSync = new DataTable();
            bool captureAllColumns = detail.TargetTableColumns.Count > 0 && detail.OnlyInTargetBeforeSync == null;

            using (var targetConnection = this.targetDbInterpreter.CreateConnection())
            {
                for (int i = 1; i <= pageCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var pagedKeyRows = GetPagedKeyRows(detail.OnlyInTargetKeyRows, pageSize, i);

                    string condition = GetKeyColumnWhereCondition(this.targetDbInterpreter, pagedKeyRows, detail.KeyColumns, detail.TargetTableColumns);

                    if (captureAllColumns)
                    {
                        var rows = await this.targetDbInterpreter.GetPagedDataTableAsync(targetConnection, detail.TargetTable,
                            detail.TargetTableColumns, null, pageSize, 1, cancellationToken, condition);
                        MergeTable(beforeSync, rows);
                    }

                    string sql = $"DELETE FROM {this.targetDbInterpreter.GetQuotedDbObjectNameWithSchema(detail.TargetTable)} {condition};";

                    sb.AppendLine(sql);
                }
            }

            if (captureAllColumns)
                detail.OnlyInTargetBeforeSync = beforeSync;

            this.Feedback($@"End generate DELETE sql for table ""{detail.TargetTable.Name}"".");

            return sb.ToString().Trim();
        }

        private static string FormatScriptValue(DbInterpreter interpreter, TableColumn column, object value)
        {
            if (value == null || value == DBNull.Value)
                return "NULL";

            if (value is byte[] bytes)
            {
                string hex = string.Concat(bytes.Select(item => item.ToString("X2", CultureInfo.InvariantCulture)));
                return interpreter.DatabaseType switch
                {
                    DatabaseType.SqlServer => $"0x{hex}",
                    DatabaseType.MySql => $"X'{hex}'",
                    DatabaseType.Postgres or DatabaseType.KingbaseES => $"decode('{hex}', 'hex')",
                    DatabaseType.Oracle or DatabaseType.DM => $"HEXTORAW('{hex}')",
                    DatabaseType.DuckDB => $"FROM_HEX('{hex}')",
                    _ => $"X'{hex}'",
                };
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
        }

        private static DataRow FindRowByKey(DataTable table, DataRow sourceRow, List<TableColumn> keyColumns)
        {
            foreach (DataRow row in table.Rows)
            {
                if (KeyValuesEqual(sourceRow, row, keyColumns))
                    return row;
            }
            return null;
        }

        private static bool ValuesEqual(object left, object right)
        {
            bool leftNull = left == null || left == DBNull.Value;
            bool rightNull = right == null || right == DBNull.Value;
            if (leftNull || rightNull)
                return leftNull && rightNull;
            if (left is byte[] leftBytes && right is byte[] rightBytes)
                return leftBytes.AsSpan().SequenceEqual(rightBytes);
            if (IsNumericType(left.GetType()) && IsNumericType(right.GetType()))
            {
                return decimal.TryParse(Convert.ToString(left, CultureInfo.InvariantCulture), NumberStyles.Any,
                           CultureInfo.InvariantCulture, out decimal leftNumber)
                       && decimal.TryParse(Convert.ToString(right, CultureInfo.InvariantCulture), NumberStyles.Any,
                           CultureInfo.InvariantCulture, out decimal rightNumber)
                       && leftNumber == rightNumber;
            }
            return string.Equals(Convert.ToString(left, CultureInfo.InvariantCulture),
                Convert.ToString(right, CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private static void MergeTable(DataTable target, DataTable source)
        {
            if (target.Columns.Count == 0)
            {
                foreach (DataColumn column in source.Columns)
                    target.Columns.Add(column.ColumnName, column.DataType);
            }

            foreach (DataRow sourceRow in source.Rows)
            {
                var row = target.NewRow();
                foreach (DataColumn column in source.Columns)
                {
                    if (target.Columns.Contains(column.ColumnName))
                        row[column.ColumnName] = sourceRow[column];
                }
                target.Rows.Add(row);
            }
        }

        private async Task<string> GetDifferentUpdateSql(DataCompareResultDetail detail, int pageSize, CancellationToken cancellationToken)
        {
            StringBuilder sb = new StringBuilder();

            this.Feedback($@"Begin to generate UPDATE sql for table ""{detail.TargetTable.Name}""...");

            int total = detail.DifferentCount;
            long pageCount = PaginationHelper.GetPageCount(total, pageSize);

            DbScriptGenerator dbScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(this.targetDbInterpreter);
            DataTable beforeSync = null;

            using (var sourceConnection = this.sourceDbInterpreter.CreateConnection())
            {
                using (var targetConnection = this.targetDbInterpreter.CreateConnection())
                {
                    for (int pageNumber = 1; pageNumber <= pageCount; pageNumber++)
                    {
                        var pagedKeyRows = GetPagedKeyRows(detail.DifferentKeyRows, pageSize, pageNumber);

                        string sourceWhere = GetKeyColumnWhereCondition(this.sourceDbInterpreter, pagedKeyRows, detail.KeyColumns);
                        string targetWhere = GetKeyColumnWhereCondition(this.targetDbInterpreter, pagedKeyRows, detail.KeyColumns, detail.TargetTableColumns);

                        string sourceOrderColumns = this.sourceDbInterpreter.GetQuotedColumnNames(detail.KeyColumns);
                        string targetOrderColumns = this.targetDbInterpreter.GetQuotedColumnNames(detail.KeyColumns);

                        DataTable sourceDataTable = await this.sourceDbInterpreter.GetPagedDataTableAsync(sourceConnection, detail.SourceTable, detail.SameTableColumns, sourceOrderColumns, pageSize, 1, cancellationToken, sourceWhere);
                        DataTable targetDataTable = await this.targetDbInterpreter.GetPagedDataTableAsync(targetConnection, detail.TargetTable, detail.SameTableColumns, targetOrderColumns, pageSize, 1, cancellationToken, targetWhere);
                        if (detail.DifferentTargetBeforeSync == null)
                            MergeTable(beforeSync ??= new DataTable(), targetDataTable);

                        foreach (DataRow sourceRow in sourceDataTable.Rows)
                        {
                            DataRow targetRow = FindRowByKey(targetDataTable, sourceRow, detail.KeyColumns);
                            if (targetRow == null)
                                continue;

                            var updateItems = new List<string>();

                            foreach (var column in detail.SameTableColumns.Where(item => !detail.KeyColumns.Any(t => t.Name == item.Name)))
                            {
                                string columnName = column.Name;
                                object sourceValue = sourceRow[columnName];
                                object targetValue = targetRow[columnName];

                                if (!ValuesEqual(sourceValue, targetValue))
                                {
                                    var targetColumn = detail.TargetTableColumns.FirstOrDefault(item => item.Name == columnName) ?? column;
                                    object parsedValue = sourceValue == null || sourceValue == DBNull.Value
                                        ? DBNull.Value
                                        : dbScriptGenerator.ParseValue(targetColumn, sourceValue, true);
                                    string strValue = FormatScriptValue(this.targetDbInterpreter, targetColumn, parsedValue);

                                    updateItems.Add($"{this.targetDbInterpreter.GetQuotedString(columnName)}={strValue}");
                                }
                            }

                            if (updateItems.Count == 0)
                                continue;

                            var keyRow = sourceRow.Table.NewRow();
                            foreach (DataColumn dataColumn in sourceRow.Table.Columns)
                                keyRow[dataColumn.ColumnName] = sourceRow[dataColumn];

                            string keyCondition = GetKeyColumnWhereCondition(this.targetDbInterpreter, new List<DataRow> { keyRow }, detail.KeyColumns, detail.TargetTableColumns);
                            string sql = $"UPDATE {this.targetDbInterpreter.GetQuotedDbObjectNameWithSchema(detail.TargetTable)} SET {string.Join(",", updateItems)} {keyCondition};";

                            sb.AppendLine(sql);
                        }

                        sb.AppendLine();
                    }
                }
            }

            if (beforeSync != null && detail.DifferentTargetBeforeSync == null)
                detail.DifferentTargetBeforeSync = beforeSync;

            this.Feedback($@"End generate UPDATE sql for table ""{detail.TargetTable.Name}"".");

            return sb.ToString().Trim();
        }

        public async Task<DataSynchronizeResult> Synchronize(List<DataCompareResultDetail> details, CancellationToken cancellationToken, List<SchemaMappingInfo> schemaMappings = null)
        {
            DataSynchronizeResult result = new DataSynchronizeResult();

            int pageSize = 100;

            try
            {
                using (var sourceConnection = this.sourceDbInterpreter.CreateConnection())
                {
                    using (var targetConnection = this.targetDbInterpreter.CreateConnection())
                    {
                        await targetConnection.OpenAsync();

                        var transaction = targetConnection.BeginTransaction();

                        foreach (var detail in details)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                await transaction.RollbackAsync();
                                break;
                            }

                            StringBuilder sb = new StringBuilder();

                            if (detail.OnlyInTargetCount > 0)
                            {
                                sb.AppendLine(await this.GetOnlyInTargetDeleteSql(detail, pageSize, cancellationToken));
                            }

                            if (detail.DifferentCount > 0)
                            {
                                sb.AppendLine(await this.GetDifferentUpdateSql(detail, pageSize, cancellationToken));
                            }

                            string sql = sb.ToString().Trim();

                            if (sql.Length > 0)
                            {
                                await this.RunCommand(this.targetDbInterpreter, targetConnection, sql, cancellationToken, transaction);
                            }

                            if (detail.OnlyInSourceCount > 0)
                            {
                                this.Feedback($@"Begin to copy data to table ""{detail.TargetTable.Name}""...");

                                int total = detail.OnlyInSourceCount;
                                long pageCount = PaginationHelper.GetPageCount(total, pageSize);
                                int count = 0;

                                this.targetDbInterpreter.Option.ScriptOutputMode = GenerateScriptOutputMode.WriteToString;

                                DbScriptGenerator dbScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(this.targetDbInterpreter);

                                for (int i = 1; i <= pageCount; i++)
                                {
                                    if (cancellationToken.IsCancellationRequested)
                                    {
                                        break;
                                    }

                                    var pagedKeyRows = GetPagedKeyRows(detail.OnlyInSourceKeyRows, pageSize, i);

                                    string whereCondition = DataCompare.GetKeyColumnWhereCondition(this.sourceDbInterpreter, pagedKeyRows, detail.KeyColumns);

                                    DataTable sourceDataTable = await this.sourceDbInterpreter.GetPagedDataTableAsync(sourceConnection, detail.SourceTable, detail.SameTableColumns, null, pageSize, 1, cancellationToken, whereCondition);

                                    count += sourceDataTable.Rows.Count;

                                    this.Feedback($@"Copying data to table ""{detail.TargetTable.Name}"" {count}/{total}...");

                                    await DbConverter.CopyData(this.sourceDbInterpreter, this.targetDbInterpreter, targetConnection, dbScriptGenerator, detail.SourceTable, detail.SourceTableColumns,
                                        detail.TargetTable, detail.SameTableColumns, sourceDataTable, true, cancellationToken, schemaMappings, null, transaction);

                                }

                                this.Feedback($@"End copy data to table ""{detail.TargetTable.Name}"".");
                            }
                        }

                        if (!cancellationToken.IsCancellationRequested)
                        {
                            await transaction.CommitAsync();
                        }

                        result.IsOK = true;
                    }
                }
            }
            catch (Exception ex)
            {
                this.Feedback(this, ex.Message, FeedbackInfoType.Error);

                result.IsOK = false;
                result.Message = ex.Message;
            }

            return result;
        }

        private async Task<ExecuteResult> RunCommand(DbInterpreter dbInterpreter, DbConnection dbConnection, string command, CancellationToken cancellationToken, DbTransaction transaction)
        {
            CommandInfo commandInfo = new CommandInfo()
            {
                CommandType = CommandType.Text,
                CommandText = command,
                Transaction = transaction,
                CancellationToken = cancellationToken
            };

            ExecuteResult result = await dbInterpreter.ExecuteNonQueryAsync(dbConnection, commandInfo);

            return result;
        }

        public static async Task<DataExportResult> ExportDifferentData(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, DataCompareResultDetail detail, int pageSize, long pageNumber, string filePath)
        {
            DataExportResult exportResult = new DataExportResult();

            try
            {
                (DataTable Data, Dictionary<int, List<DataCompareValueInfo>> ValueInfos) result = await DataCompare.GetDifferentData(sourceDbInterpreter, targetDbInterpreter, detail, pageSize, pageNumber);

                Func<int, int, bool> isDifferentValue = (rowIndex, columnIndex) =>
                {
                    if (result.ValueInfos.ContainsKey(rowIndex))
                    {
                        var rowData = result.ValueInfos[rowIndex];

                        if (columnIndex >= 0 && columnIndex < rowData.Count)
                        {
                            var valueInfo = rowData[columnIndex];

                            return valueInfo.IsDifferent;
                        }
                    }

                    return false;
                };

                ExportDataOption option = new ExportDataOption() { FilePath = filePath, ShowColumnNames = true };

                ExcelWriter writer = new ExcelWriter(option);

                DataTable dataTable = result.Data;

                GridData gridData = new GridData() { Columns = new List<GridColumn>(), Rows = new List<GridRow>() };

                foreach (DataColumn column in dataTable.Columns)
                {
                    gridData.Columns.Add(new GridColumn() { Name = GetDifferentDataColumnDisplayText(column.ColumnName) });
                }

                int rowIndex = 0;

                foreach (DataRow row in dataTable.Rows)
                {
                    GridRow gridRow = new GridRow() { Cells = new List<GridCell>() };

                    int columnIndex = 0;

                    foreach (DataColumn column in dataTable.Columns)
                    {
                        object value = row[column.ColumnName];

                        GridCell gridCell = new GridCell();
                        gridCell.Content = ValueHelper.IsNullValue(value) ? "NULL" : value.ToString(); ;

                        if (isDifferentValue(rowIndex, columnIndex))
                        {
                            gridCell.HighlightMode = GridCellHighlightMode.Foreground;
                        }

                        gridRow.Cells.Add(gridCell);

                        columnIndex++;
                    }

                    rowIndex++;

                    gridData.Rows.Add(gridRow);
                }

                filePath = writer.Write(gridData, detail.SourceTable.Name);

                if (File.Exists(filePath))
                {
                    exportResult.IsOK = true;
                    exportResult.FilePath = filePath;
                }
            }
            catch (Exception ex)
            {
                exportResult.Message = ex.Message;
            }

            return exportResult;
        }

        public void Subscribe(IObserver<FeedbackInfo> observer)
        {
            this.observer = observer;
        }

        public void Feedback(string info)
        {
            this.Feedback(this, info);
        }

        public void Feedback(object owner, string content, FeedbackInfoType infoType = FeedbackInfoType.Info, bool enableLog = true, bool suppressError = false)
        {
            FeedbackInfo info = new FeedbackInfo() { InfoType = infoType, Message = StringHelper.ToSingleEmptyLine(content), Owner = owner };

            FeedbackHelper.Feedback(suppressError ? null : this.observer, info, enableLog);
        }
    }
}

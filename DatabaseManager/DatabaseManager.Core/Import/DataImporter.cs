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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Table = DatabaseInterpreter.Model.Table;

namespace DatabaseManager.Core
{
    public class DataImporter
    {
        private IObserver<FeedbackInfo> observer;
        public string LastErrorMessage { get; private set; }

        /// <summary>导入选项（跳过行 / 类型校验 / 跳过错误行）。</summary>
        public DataImportOption Option { get; set; } = new DataImportOption();

        public void Subscribe(IObserver<FeedbackInfo> observer)
        {
            this.observer = observer;
        }

        public async Task<(bool Success, DataValidateResult ValidateResult)> Import(DbInterpreter dbInterpreter, Table table, SourceFileInfo info, List<DataImportColumnMapping> columnMappings, CancellationToken cancellationToken)
        {
            LastErrorMessage = null;
            dbInterpreter.Option.ScriptOutputMode = GenerateScriptOutputMode.WriteToString;
            dbInterpreter.Option.ThrowExceptionWhenErrorOccurs = true;

            string tableName = table.Name;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (DbConnection connection = dbInterpreter.CreateConnection())
                {
                    string filePath = info.FilePath;

                    string fileExtension = Path.GetExtension(filePath).ToLower();

                    DataReadResult result = null;

                    this.Feedback("Begin to read file data...");

                    if (fileExtension == ".csv")
                    {
                        result = this.ReadFromCsv(info, tableName);
                    }
                    else if (fileExtension == ".xlsx")
                    {
                        result = this.ReadFromExcel(info, tableName);
                    }
                    else if (fileExtension == ".json")
                    {
                        result = this.ReadFromJson(info, tableName);
                    }
                    else if (fileExtension == ".xml")
                    {
                        result = this.ReadFromXml(info, tableName);
                    }

                    if (result == null)
                    {
                        throw new NotSupportedException($@"Unsupported import file type: ""{fileExtension}"". Supported: .csv/.xlsx/.json/.xml");
                    }

                    var sourceColumns = result.GetColumnNames();
                    if (this.Option.SkipRows > 0 && result.Data != null && result.Data.Count > 0)
                    {
                        int skipped = this.SkipSourceRows(result, this.Option.SkipRows);
                        this.Feedback($"Skipped {skipped} source rows (resume import).");
                    }

                    this.Feedback("End read file data.");
                    cancellationToken.ThrowIfCancellationRequested();

                    SchemaInfoFilter filter = new SchemaInfoFilter() { Schema = table.Schema, TableNames = [tableName] };
                    var columns = (await dbInterpreter.GetTableColumnsAsync(connection, filter))
                        .OrderBy(column => column.Order).ToList();
                    var bindings = BuildColumnBindings(sourceColumns, info.FirstRowIsColumnName, columns, columnMappings);
                    var sortedColumns = bindings.Select(binding => binding.Target).ToList();
                    var mappingsByTarget = bindings.Where(binding => binding.Mapping != null)
                        .ToDictionary(binding => binding.Target.Name, binding => binding.Mapping, StringComparer.Ordinal);
                    var pagedData = this.GetPagedData(result, bindings);

                    this.Feedback("Begin to validate data...");

                    DataValidateResult validateResult = await this.ValidateData(dbInterpreter, connection, table, sortedColumns, filter, pagedData, mappingsByTarget);

                    this.Feedback("End validate data.");
                    cancellationToken.ThrowIfCancellationRequested();

                    validateResult.Columns = sortedColumns;

                    if (validateResult.IsValid == false)
                    {
                        if (!this.Option.ContinueOnInvalidRows)
                        {
                            return (false, validateResult);
                        }

                        int invalidRowCount = validateResult.Rows == null ? 0 : validateResult.Rows.Count(item => !item.IsValid);

                        pagedData = this.ExcludeInvalidRows(pagedData, validateResult);

                        this.Feedback($"Skip {invalidRowCount} invalid rows and continue importing.");

                        if (pagedData.Sum(item => item.Value.Count) == 0)
                        {
                            return (false, validateResult);
                        }
                    }

                    if (connection.State != ConnectionState.Open) await connection.OpenAsync(cancellationToken);

                    await using var trans = await connection.BeginTransactionAsync(cancellationToken);
                    bool commitStarted = false;
                    try
                    {
                        DbScriptGenerator targetDbScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(dbInterpreter);
                        this.Feedback("Begin to insert data...");

                        int total = pagedData.Sum(page => page.Value.Count);
                        int count = 0;
                        foreach (var data in pagedData)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var rows = data.Value;
                            await DbConverter.InsertData(dbInterpreter, connection, targetDbScriptGenerator, table, sortedColumns, rows.Values.ToList(), cancellationToken, trans);
                            count += rows.Count;
                            this.Feedback($"Prepared {count}/{total} rows (not yet committed).");
                        }

                        this.Feedback("End insert data.");
                        cancellationToken.ThrowIfCancellationRequested();

                        // Once commit starts, do not let a late cancel imply that no rows were written.
                        commitStarted = true;
                        await trans.CommitAsync(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        if (ex is not DbCommandException { HasRollbackedTransaction: true })
                        {
                            try { await trans.RollbackAsync(CancellationToken.None); }
                            catch (Exception rollbackError)
                            {
                                throw new InvalidOperationException(
                                    $"无法确认导入事务已回滚，请先核对目标表再重试。原错误：{ex.Message}；回滚错误：{rollbackError.Message}",
                                    new AggregateException(ex, rollbackError));
                            }
                        }
                        if (commitStarted)
                            throw new InvalidOperationException($"提交失败，无法确认最终写入结果，请先核对目标表再重试：{ex.Message}", ex);
                        if (cancellationToken.IsCancellationRequested)
                            throw new OperationCanceledException("导入已取消，事务已回滚。", ex, cancellationToken);
                        throw;
                    }

                    // 跳过错误行继续导入时，把校验结果一并返回，供 UI 展示错误行报告。
                    return (true, this.Option.ContinueOnInvalidRows && validateResult.IsValid == false ? validateResult : null);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LastErrorMessage = ex.Message;
                this.HandleError(ex);

                return (false, null);
            }
        }

        private sealed record ColumnBinding(int SourceIndex, TableColumn Target, DataImportColumnMapping Mapping = null);

        private static List<ColumnBinding> BuildColumnBindings(string[] headers, bool hasHeader,
            List<TableColumn> columns, List<DataImportColumnMapping> requested)
        {
            var duplicate = headers.Where(h => !string.IsNullOrWhiteSpace(h))
                .GroupBy(h => h, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new InvalidDataException($"文件中存在重复列名「{duplicate.Key}」，请先修正表头。");

            var targetNames = columns.Select(column => column.Name).ToArray();
            var result = new List<ColumnBinding>();
            var usedSources = new HashSet<int>();
            var usedTargets = new HashSet<string>(StringComparer.Ordinal);

            void Add(int sourceIndex, TableColumn target, DataImportColumnMapping mapping = null)
            {
                if (target.IsComputed)
                {
                    if (mapping != null)
                        throw new InvalidDataException($"目标列「{target.Name}」是计算列，不能直接导入。");
                    return;
                }
                if (!usedSources.Add(sourceIndex))
                    throw new InvalidDataException($"文件列「{headers[sourceIndex]}」不能重复映射。");
                if (!usedTargets.Add(target.Name))
                    throw new InvalidDataException($"多个文件列映射到了同一个目标列「{target.Name}」。");
                result.Add(new ColumnBinding(sourceIndex, target, mapping));
            }

            if (requested != null)
            {
                // Explicit mapping is an allowlist, even if there are no entries.
                foreach (var mapping in requested)
                {
                    int source = FindColumn(headers, mapping.FileColumnName, "文件");
                    if (source < 0) throw new InvalidDataException($"文件列「{mapping.FileColumnName}」不存在。");
                    int target = FindColumn(targetNames, mapping.TableColumName, "目标");
                    if (target < 0) throw new InvalidDataException($"目标列「{mapping.TableColumName}」不存在。");
                    Add(source, columns[target], mapping);
                }
            }
            else if (hasHeader)
            {
                for (int index = 0; index < headers.Length; index++)
                {
                    int target = FindColumn(targetNames, headers[index], "目标");
                    if (target >= 0) Add(index, columns[target]);
                }
            }
            else
            {
                if (headers.Length > columns.Count)
                    throw new InvalidDataException("文件列数多于目标表列数，请使用列映射选择要导入的列。");
                for (int index = 0; index < headers.Length; index++)
                    Add(index, columns[index]);
            }

            if (result.Count == 0)
                throw new InvalidDataException("没有可导入的列，请核对文件表头或填写有效的列映射。");
            return result.OrderBy(binding => binding.Target.Order).ToList();
        }

        private static int FindColumn(string[] names, string name, string role)
        {
            if (string.IsNullOrWhiteSpace(name)) return -1;
            int exact = Array.IndexOf(names, name);
            if (exact >= 0) return exact;

            int found = -1;
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) continue;
                if (found >= 0)
                    throw new InvalidDataException($"{role}列「{name}」存在多个大小写匹配项，请填写准确的列名。");
                found = i;
            }
            return found;
        }

        private Dictionary<int, Dictionary<int, Dictionary<string, object>>> GetPagedData(DataReadResult result, List<ColumnBinding> bindings)
        {
            Dictionary<int, Dictionary<int, Dictionary<string, object>>> dict = new Dictionary<int, Dictionary<int, Dictionary<string, object>>>();
            Dictionary<int, Dictionary<int, object>> data = result.Data;

            int batchCount = 500;
            int pageNumber = data.Count % batchCount == 0 ? data.Count / batchCount : data.Count / batchCount + 1;

            for (int i = 1; i <= pageNumber; i++)
            {
                var pagedData = data.Skip((i - 1) * batchCount).Take(batchCount);

                Dictionary<int, Dictionary<string, object>> dataList = new Dictionary<int, Dictionary<string, object>>();

                foreach (var row in pagedData)
                {
                    int rowIndex = row.Key;

                    Dictionary<int, object> rowData = row.Value;

                    Dictionary<string, object> dictRow = new Dictionary<string, object>();

                    foreach (var binding in bindings)
                    {
                        if (!rowData.TryGetValue(binding.SourceIndex, out object value))
                            throw new InvalidDataException($"数据行缺少第 {binding.SourceIndex + 1} 个文件列（目标列「{binding.Target.Name}」）。");
                        dictRow.Add(binding.Target.Name, value);
                    }

                    dataList.Add(rowIndex, dictRow);
                }

                dict.Add(i, dataList);
            }

            return dict;
        }

        private CommandInfo GetCommandInfo(string commandText, Dictionary<string, object> parameters = null, DbTransaction transaction = null)
        {
            CommandInfo commandInfo = new CommandInfo()
            {
                CommandType = CommandType.Text,
                CommandText = commandText,
                Parameters = parameters,
                Transaction = transaction
            };

            return commandInfo;
        }

        private async Task<DataValidateResult> ValidateData(DbInterpreter dbInterpreter, DbConnection connection, Table table, List<TableColumn> columns, SchemaInfoFilter filter, Dictionary<int, Dictionary<int, Dictionary<string, object>>> pagedData, Dictionary<string, DataImportColumnMapping> mappingsByTarget)
        {
            DataValidateResult validateResult = new DataValidateResult();

            var primaryKey = (await dbInterpreter.GetTablePrimaryKeysAsync(connection, filter)).FirstOrDefault();

            var uniqueIndexes = (await dbInterpreter.GetTableIndexesAsync(connection, filter)).Where(item => item.IsPrimary || item.IsUnique);

            List<TableChild> tableChildren = new List<TableChild>();

            if (primaryKey != null)
            {
                tableChildren.Add(primaryKey);
            }

            tableChildren.AddRange(uniqueIndexes);

            Dictionary<int, Dictionary<string, object>> rows = pagedData.SelectMany(item => item.Value).ToDictionary();

            Dictionary<string, List<string>> dictUnique = new Dictionary<string, List<string>>();
            Dictionary<string, TablePrimaryKey> dictReferenceTablePrimaryKey = new Dictionary<string, TablePrimaryKey>();
            Dictionary<string, IEnumerable<TableIndex>> dictReferenceTableUniqueIndexes = new Dictionary<string, IEnumerable<TableIndex>>();

            foreach (var row in rows)
            {
                int rowIndex = row.Key;
                Dictionary<string, object> rowData = row.Value;

                DataValidateResultRow resultRow = new DataValidateResultRow() { RowIndex = rowIndex };

                List<DataValidateResultCell> cells = new List<DataValidateResultCell>();

                int i = 0;

                foreach (TableColumn column in columns)
                {
                    string columnName = column.Name;

                    if (rowData.ContainsKey(columnName))
                    {
                        object value = rowData[columnName];

                        bool isValid = true;
                        string invalidMessage = null;

                        if (value == null || value?.ToString() == string.Empty)
                        {
                            if (column.IsRequired)
                            {
                                isValid = false;
                                invalidMessage = $"{columnName} is required.";
                            }
                        }
                        else
                        {
                            bool skipForeignKeyCheck = false;

                            if (this.Option.ValidateTypes)
                            {
                                string typeError = this.ValidateColumnValue(column, value);

                                if (typeError != null)
                                {
                                    isValid = false;
                                    invalidMessage = typeError;
                                    skipForeignKeyCheck = true;
                                }
                            }

                            var mapping = !skipForeignKeyCheck && mappingsByTarget.TryGetValue(columnName, out var resolvedMapping) ? resolvedMapping : null;

                            if (mapping != null)
                            {
                                string referencedTableName = mapping.ReferencedTableName;
                                string referencedTableColumnName = mapping.ReferencedTableColumnName;

                                if(!string.IsNullOrEmpty(referencedTableName) && !string.IsNullOrEmpty(referencedTableColumnName))
                                {
                                    var referencedTableFilter = new SchemaInfoFilter() { TableNames = [referencedTableName] };

                                    TablePrimaryKey referencedTablePrimaryKey = null;

                                    if (dictReferenceTablePrimaryKey.ContainsKey(referencedTableName))
                                    {
                                        referencedTablePrimaryKey = dictReferenceTablePrimaryKey[referencedTableName];
                                    }
                                    else
                                    {
                                        referencedTablePrimaryKey = (await dbInterpreter.GetTablePrimaryKeysAsync(connection, referencedTableFilter)).FirstOrDefault();

                                        dictReferenceTablePrimaryKey.Add(referencedTableName, referencedTablePrimaryKey);
                                    }

                                    if (referencedTablePrimaryKey == null)
                                    {
                                        isValid = false;
                                        invalidMessage = $@"Referenced table ""{referencedTableName}"" has no primary key.";
                                    }
                                    else
                                    {
                                        IEnumerable<TableIndex> referencedTableUniqueIndexes = null;

                                        if (dictReferenceTableUniqueIndexes.ContainsKey(referencedTableName))
                                        {
                                            referencedTableUniqueIndexes = dictReferenceTableUniqueIndexes[referencedTableName];
                                        }
                                        else
                                        {
                                            referencedTableUniqueIndexes = (await dbInterpreter.GetTableIndexesAsync(connection, referencedTableFilter)).Where(item => item.IsUnique);

                                            dictReferenceTableUniqueIndexes.Add(referencedTableName, referencedTableUniqueIndexes);
                                        }

                                        if (!referencedTableUniqueIndexes.Any(item => item.Columns.Any(t => t.ColumnName == referencedTableColumnName)))
                                        {
                                            isValid = false;
                                            invalidMessage = $@"Referenced table ""{referencedTableName}""'s unique columns doesn't contains column ""{referencedTableColumnName}"".";
                                        }
                                        else
                                        {
                                            string dataType = mapping.ReferencedTableColumnDataType;

                                            bool isCharType = DataTypeHelper.IsCharType(dataType, dbInterpreter.DatabaseType == DatabaseType.Sqlite);

                                            string strValue = $"{(isCharType ? "'" : "")}{value.ToString()?.Replace("'", "''")}{(isCharType ? "'" : "")}";

                                            string sql = $"SELECT {dbInterpreter.GetQuotedString(referencedTablePrimaryKey.Columns.First().ColumnName)} FROM {dbInterpreter.GetQuotedString(referencedTableName)} where {dbInterpreter.GetQuotedString(referencedTableColumnName)}={strValue}";

                                            object referencedKeyValue = await dbInterpreter.GetScalarAsync(connection, sql);

                                            if (referencedKeyValue == null || referencedKeyValue?.ToString() == string.Empty)
                                            {
                                                isValid = false;
                                                invalidMessage = $@"{value} doesn't exists in table ""{referencedTableName}"".";
                                            }
                                            else
                                            {
                                                rowData[columnName] = referencedKeyValue;
                                            }
                                        }
                                    }
                                }                           
                            }
                        }

                        cells.Add(new DataValidateResultCell() { ColumnIndex = i, IsValid = isValid, Content = value?.ToString(), InvalidMessage = invalidMessage });
                    }

                    i++;
                }

                foreach (var child in tableChildren)
                {
                    IEnumerable<IndexColumn> indexColumns = null;

                    if (child is TablePrimaryKey pk)
                    {
                        indexColumns = pk.Columns;
                    }
                    else if (child is TableIndex index)
                    {
                        indexColumns = index.Columns;
                    }

                    if (indexColumns == null)
                    {
                        continue;
                    }

                    string indexColumnNames = string.Join("_", indexColumns.Select(item => item.ColumnName));

                    List<string> values = new List<string>();

                    foreach (var column in indexColumns)
                    {
                        string columnName = column.ColumnName;

                        if (rowData.ContainsKey(columnName))
                        {
                            object value = rowData[columnName];

                            values.Add(value?.ToString());
                        }
                    }

                    string indexColumnValues = string.Join("_", values);

                    if (!dictUnique.ContainsKey(indexColumnNames))
                    {
                        dictUnique.Add(indexColumnNames, new List<string>() { indexColumnValues });
                    }
                    else
                    {
                        var existingValues = dictUnique[indexColumnNames];

                        if (existingValues.Contains(indexColumnValues))
                        {
                            resultRow.IsValid = false;

                            if (resultRow.InvalidMessages == null)
                            {
                                resultRow.InvalidMessages = new List<DataValidateResultRowInvalidMessage>();
                            }

                            DataValidateResultRowInvalidMessage invalidMessage = new DataValidateResultRowInvalidMessage();
                            invalidMessage.Message = $"{indexColumnNames} is duplicate.";
                            invalidMessage.ColumnIndexes = this.FindColumnIndexes(columns, indexColumns);

                            resultRow.InvalidMessages.Add(invalidMessage);
                        }
                        else
                        {
                            dictUnique[indexColumnNames].Add(indexColumnValues);
                        }
                    }
                }

                resultRow.Cells = cells;

                if (validateResult.Rows == null)
                {
                    validateResult.Rows = new List<DataValidateResultRow>();
                }

                validateResult.Rows.Add(resultRow);
            }

            return validateResult;
        }

        private List<int> FindColumnIndexes(List<TableColumn> columns, IEnumerable<IndexColumn> indexColumns)
        {
            List<int> columnIndexes = new List<int>();

            foreach (var indexColumn in indexColumns)
            {
                for (int i = 0; i < columns.Count; i++)
                {
                    if (columns[i].Name == indexColumn.ColumnName)
                    {
                        columnIndexes.Add(i);
                        break;
                    }
                }
            }

            return columnIndexes;
        }

        public string WriteValidateResultToExcel(DataValidateResult result, Table table, bool firstRowIsColumnName, List<DataImportColumnMapping> columnMappings = null)
        {
            GridData gridData = new GridData();

            gridData.Columns = new List<GridColumn>();

            foreach (var column in result.Columns)
            {
                string columnName = null;

                if (columnMappings != null && columnMappings.Count > 0)
                {
                    var mapping = columnMappings.FirstOrDefault(item => item.TableColumName == column.Name);

                    if (mapping != null)
                    {
                        columnName = mapping.FileColumnName;
                    }
                }

                if (string.IsNullOrEmpty(columnName))
                {
                    columnName = column.Name;
                }

                gridData.Columns.Add(new GridColumn() { Name = columnName });
            }          

            foreach (DataValidateResultRow resultRow in result.Rows)
            {
                GridRow row = new GridRow();              

                if (resultRow.InvalidMessages != null)
                {
                    row.Comments = new List<GridRowComment>();

                    foreach (var invalidMessage in resultRow.InvalidMessages)
                    {
                        GridRowComment comment = new GridRowComment();
                        comment.Comment = invalidMessage.Message;
                        comment.ColumnIndexes = invalidMessage.ColumnIndexes;

                        row.Comments.Add(comment);
                    }
                }

                if (gridData.Rows == null)
                {
                    gridData.Rows = new List<GridRow>();
                }

                gridData.Rows.Add(row);

                if (resultRow.Cells != null)
                {
                    int cellIndex = 0;

                    foreach (var resultCell in resultRow.Cells)
                    {
                        GridCell cell = new GridCell();

                        cell.Content = resultCell.Content;
                        cell.Comment = resultCell.InvalidMessage;

                        if (resultCell.IsValid == false)
                        {
                            cell.HighlightMode =  GridCellHighlightMode.Background;
                        }
                        else if (row.Comments != null && row.Comments.Any(item => item.ColumnIndexes.Contains(cellIndex)))
                        {
                            cell.HighlightMode = GridCellHighlightMode.Background;
                        }

                        if (row.Cells == null)
                        {
                            row.Cells = new List<GridCell>();
                        }

                        row.Cells.Add(cell);

                        cellIndex++;
                    }
                }
            }

            try
            {
                ExcelWriter writer = new ExcelWriter(new ExportDataOption() { ShowColumnNames = firstRowIsColumnName, IsTemporary = true });

                string filePath = writer.Write(gridData, table.Name);

                return filePath;
            }
            catch (Exception ex)
            {
                this.HandleError(ex);

                return null;
            }
        }

        public DataReadResult ReadFromCsv(SourceFileInfo info, string tableName)
        {
            CsvReader reader = new CsvReader(info);

            return reader.Read();
        }

        public DataReadResult ReadFromExcel(SourceFileInfo info, string tableName)
        {
            ExcelReader reader = new ExcelReader(info);

            return reader.Read();
        }

        public DataReadResult ReadFromJson(SourceFileInfo info, string tableName)
        {
            JsonDataReader reader = new JsonDataReader(info);

            return reader.Read();
        }

        public DataReadResult ReadFromXml(SourceFileInfo info, string tableName)
        {
            XmlDataReader reader = new XmlDataReader(info);

            return reader.Read();
        }

        /// <summary>跳过文件开头的 N 行数据并重新编号（断点续导）。</summary>
        private int SkipSourceRows(DataReadResult result, int skipRows)
        {
            if (skipRows <= 0 || result.Data == null || result.Data.Count == 0)
            {
                return 0;
            }

            var remaining = result.Data.OrderBy(item => item.Key)
                .Skip(skipRows)
                .Select((item, index) => new { index, item.Value })
                .ToDictionary(item => item.index, item => item.Value);

            int skipped = result.Data.Count - remaining.Count;

            result.Data = remaining;

            return skipped;
        }

        /// <summary>从分批数据中剔除校验失败的行（跳过错误行继续导入时使用）。</summary>
        private Dictionary<int, Dictionary<int, Dictionary<string, object>>> ExcludeInvalidRows(Dictionary<int, Dictionary<int, Dictionary<string, object>>> pagedData, DataValidateResult validateResult)
        {
            if (validateResult.Rows == null)
            {
                return pagedData;
            }

            var invalidRowIndexes = new HashSet<int>(validateResult.Rows.Where(item => !item.IsValid).Select(item => item.RowIndex));

            var filtered = new Dictionary<int, Dictionary<int, Dictionary<string, object>>>();

            foreach (var page in pagedData)
            {
                var keptRows = page.Value.Where(item => !invalidRowIndexes.Contains(item.Key))
                    .ToDictionary(item => item.Key, item => item.Value);

                if (keptRows.Count > 0)
                {
                    filtered.Add(page.Key, keptRows);
                }
            }

            return filtered;
        }

        /// <summary>校验单元格值与列类型是否兼容（不兼容返回错误消息，兼容返回 null）。校验过程异常时不阻塞导入。</summary>
        private string ValidateColumnValue(TableColumn column, object value)
        {
            try
            {
                string dataType = column.DataType;
                string text = value?.ToString() ?? string.Empty;

                if (text.Length == 0)
                {
                    return null;
                }

                if (DataTypeHelper.IsBinaryType(dataType) || DataTypeHelper.IsGeometryType(dataType)
                    || DataTypeHelper.IsCharType(dataType) || DataTypeHelper.IsTextType(dataType))
                {
                    return null;
                }

                if (DataTypeHelper.IsDateOrTimeType(dataType))
                {
                    return DateTime.TryParse(text, out _)
                        ? null
                        : $@"Value ""{text}"" can't be converted to {dataType}.";
                }

                if (IsNumericDataType(dataType))
                {
                    return decimal.TryParse(text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _)
                        ? null
                        : $@"Value ""{text}"" can't be converted to {dataType}.";
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsNumericDataType(string dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType))
            {
                return false;
            }

            return System.Text.RegularExpressions.Regex.IsMatch(
                dataType,
                @"\b(int|integer|bigint|smallint|tinyint|mediumint|decimal|numeric|number|float|double|real|money|bit)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private void HandleError(Exception ex)
        {
            string errMsg = ExceptionHelper.GetExceptionDetails(ex);

            this.Feedback(this, errMsg, FeedbackInfoType.Error, true);
        }

        private void Feedback(string content)
        {
            this.Feedback(this, content);
        }

        private void Feedback(object owner, string content, FeedbackInfoType infoType = FeedbackInfoType.Info, bool enableLog = true, bool suppressError = false)
        {
            FeedbackInfo info = new FeedbackInfo() { InfoType = infoType, Message = StringHelper.ToSingleEmptyLine(content), Owner = owner };

            FeedbackHelper.Feedback(suppressError ? null : this.observer, info, enableLog);
        }
    }
}

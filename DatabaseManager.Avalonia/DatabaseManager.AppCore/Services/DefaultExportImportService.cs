using System.Data;
using System.IO;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.AppCore.Models;
using DatabaseManager.Core;
using DatabaseManager.Core.Model;
using DatabaseManager.FileUtility;
using DatabaseManager.FileUtility.Model;

namespace DatabaseManager.AppCore.Services;

/// <summary>
/// 导入 / 导出服务实现（阶段 6 / M6）。
/// 复用 <c>DatabaseManager.Core.DataExporter</c> / <c>DataImporter</c> 与 <c>DatabaseManager.FileUtility</c>
/// 完成表/视图数据到 CSV / Excel 的导入导出，支持列映射。
/// </summary>
public class DefaultExportImportService : IExportImportService
{
    private readonly IDbConnectionService _connectionService;

    public DefaultExportImportService(IDbConnectionService connectionService)
    {
        _connectionService = connectionService;
    }

    public IReadOnlyList<string> GetExportFormats()
        => new[] { "Excel", "CSV", "SQL", "JSON", "XML" };

    public async Task<IReadOnlyList<ExportTableItem>> GetTablesAsync(
        ConnectionItem connection,
        CancellationToken cancellationToken = default)
    {
        var interpreter = CreateInterpreter(connection);
        var schemaInfo = await interpreter.GetSchemaInfoAsync(new SchemaInfoFilter
        {
            DatabaseObjectType = DatabaseObjectType.Table | DatabaseObjectType.View,
        });

        var list = new List<ExportTableItem>();
        foreach (var t in schemaInfo.Tables.OrderBy(x => x.Schema).ThenBy(x => x.Name))
        {
            list.Add(new ExportTableItem(
                t.Name,
                t.Schema,
                t.Schema is null ? t.Name : $"{t.Schema}.{t.Name}",
                isView: false));
        }
        foreach (var v in schemaInfo.Views.OrderBy(x => x.Schema).ThenBy(x => x.Name))
        {
            list.Add(new ExportTableItem(
                v.Name,
                v.Schema,
                v.Schema is null ? v.Name : $"{v.Schema}.{v.Name}",
                isView: true));
        }
        return list;
    }

    public async Task<IReadOnlyList<string>> GetTableColumnsAsync(
        ConnectionItem connection,
        string tableName,
        string? schema,
        CancellationToken cancellationToken = default)
    {
        var interpreter = CreateInterpreter(connection);
        var filter = new SchemaInfoFilter { Schema = schema, TableNames = new[] { tableName } };
        var columns = await interpreter.GetTableColumnsAsync(filter);
        return columns.OrderBy(column => column.Order).Select(column => column.Name).ToList();
    }

    public async Task<ExportResult> ExportDataAsync(
        ConnectionItem connection,
        string tableName,
        string? schema,
        bool isView,
        string format,
        string filePath,
        bool showColumnNames = true,
        string? encodingName = null,
        long startPageNumber = 1,
        Action<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
    {
        var result = new ExportResult();
        string? stagingPath = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destination = Path.GetFullPath(filePath);
            if (ConnectionHelper.IsFileDatabase(ConnectionHelper.ParseDatabaseType(connection.DatabaseType)) &&
                !string.IsNullOrWhiteSpace(connection.Database) && connection.Database != ":memory:")
            {
                var source = Path.GetFullPath(connection.Database);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (new[] { source, source+"-wal", source+"-shm", source+"-journal", source+".wal" }.Any(protectedPath => string.Equals(protectedPath, destination, comparison)))
                    throw new InvalidOperationException("不能将导出文件写入源数据库或其日志文件。");
            }
            var original = new FileInfo(destination);
            (long Length, DateTime Modified)? originalStamp = original.Exists ? (original.Length, original.LastWriteTimeUtc) : null;
            if (startPageNumber > 1 && original.Exists)
                throw new InvalidOperationException("从指定页导出的只是剩余数据，请另存新文件。");
            // Keeping the staging file alongside the destination makes the final replacement
            // a rename on the same volume, not a copy that can leave a partial output.
            stagingPath = Path.Combine(Path.GetDirectoryName(destination)!,
                $".dbm-export-{Guid.NewGuid():N}{Path.GetExtension(destination)}");
            var interpreter = CreateInterpreter(connection);
            interpreter.Option.ThrowExceptionWhenErrorOccurs = true;
            var option = new ExportSpecificDataOption
            {
                FileType = ParseExportFileType(format),
                ShowColumnNames = showColumnNames,
                FilePath = stagingPath,
                ExportAllThatMeetCondition = true,
                PageSize = 1000,
                EncodingName = encodingName ?? string.Empty,
                StartPageNumber = Math.Max(1, startPageNumber),
            };

            bool isSql = option.FileType == ExportFileType.SQL;
            if (isSql)
            {
                // Catalog queries in some providers interpolate names into SQL literals.
                if (UnsupportedCatalogIdentifier(schema) || UnsupportedCatalogIdentifier(tableName))
                    throw new NotSupportedException("SQL 导出暂不支持含单引号或反斜线的架构名或对象名；未生成脚本。");
                interpreter.Option.QuoteAndQualifyExportIdentifiers = true;
                interpreter.Option.ObjectFetchMode = DatabaseObjectFetchMode.Details;
                interpreter.Option.AllowSqlServerDefaultDatabaseFallback = false;
            }

            var filter = new SchemaInfoFilter
            {
                Schema = schema,
                TableNames = new[] { tableName },
                ColumnType = isView ? ColumnType.ViewColumn : ColumnType.TableColumn,
            };
            var tableColumns = await interpreter.GetTableColumnsAsync(filter);
            if (isSql)
            {
                var isSqlite = interpreter.DatabaseType == DatabaseType.Sqlite;
                if (isSqlite && !string.IsNullOrEmpty(schema) && !string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("SQLite SQL 导出仅支持当前连接的 main 架构。");

                tableColumns = tableColumns.Where(column =>
                    string.Equals(column.TableName, tableName, StringComparison.Ordinal)
                    && (isSqlite || string.IsNullOrEmpty(schema) || string.Equals(column.Schema, schema, StringComparison.Ordinal)))
                    .ToList();

                if (isSqlite)
                {
                    schema = "main";
                }
                else
                {
                    var schemas = tableColumns.Select(column => column.Schema).Distinct(StringComparer.Ordinal).ToArray();
                    if (schemas.Length != 1 || string.IsNullOrWhiteSpace(schemas[0]))
                        throw new InvalidOperationException("无法唯一确认 SQL 导出的对象架构，请明确指定架构并核对对象名称。");
                    schema = schemas[0];
                }
                if (tableColumns.Count == 0)
                    throw new InvalidOperationException("没有读取到目标对象的列定义，未生成 SQL 文件。");
            }

            DatabaseObject dbObject = isView
                ? new View { Schema = schema, Name = tableName }
                : new Table { Schema = schema, Name = tableName };
            var columns = tableColumns.Select(c => new DataExportColumn
            {
                ColumnName = c.Name,
                DataType = c.DataType,
                DisplayName = c.Name,
                SourceMetadata = isSql ? c : null,
            }).ToList();

            onFeedback?.Invoke($"正在导出 {tableName} 数据到 {format}...");

            var exporter = new DataExporter();
            exporter.Subscribe(new ExportFeedbackObserver(onFeedback));

            var exportResult = await exporter.Export(interpreter, dbObject, columns, option, cancellationToken);

            if (exportResult.IsOK)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = new FileInfo(destination);
                (long Length, DateTime Modified)? currentStamp = current.Exists ? (current.Length, current.LastWriteTimeUtc) : null;
                if (currentStamp != originalStamp)
                    throw new IOException("导出目标文件在写入过程中发生变化，已保留现有文件。");
                File.Move(stagingPath, destination, overwrite: originalStamp.HasValue);
                result.IsSuccess = true;
                result.FilePath = filePath;
                result.Message = $"导出成功：{filePath}";
                onFeedback?.Invoke(result.Message);
            }
            else
            {
                result.IsSuccess = false;
                result.Message = exportResult.Message ?? "导出失败。";
                onFeedback?.Invoke(result.Message);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.IsCancelled = true;
            result.Message = "导出已取消，未替换目标文件。";
            onFeedback?.Invoke(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            result.Message = $"导出失败：{ex.Message}";
            onFeedback?.Invoke(result.Message);
            return result;
        }
        finally
        {
            if (stagingPath is not null)
            {
                try { File.Delete(stagingPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public async Task<ImportResult> ImportDataAsync(
        ConnectionItem connection,
        string tableName,
        string? schema,
        string filePath,
        bool firstRowIsColumnName = true,
        IReadOnlyList<ColumnMappingItem>? columnMappings = null,
        string? encodingName = null,
        int skipRows = 0,
        bool continueOnInvalidRows = false,
        Action<string>? onFeedback = null,
        CancellationToken cancellationToken = default)
    {
        var result = new ImportResult();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var interpreter = CreateInterpreter(connection);
            var table = new Table { Schema = schema, Name = tableName };

            var sourceFileInfo = new SourceFileInfo
            {
                FilePath = filePath,
                FirstRowIsColumnName = firstRowIsColumnName,
                EncodingName = encodingName ?? string.Empty,
            };

            // 将 UI 友好的列映射转换为核心库模型。
            // UI 语义：SourceColumn = 文件列名，TargetColumn = 表列名。
            List<DataImportColumnMapping>? mappings = null;
            if (columnMappings is not null)
            {
                mappings = columnMappings.Select(m => new DataImportColumnMapping
                {
                    TableColumName = m.TargetColumn,
                    FileColumnName = m.SourceColumn,
                }).ToList();
            }

            onFeedback?.Invoke($"正在从 {Path.GetFileName(filePath)} 导入数据到 {tableName}...");

            var importer = new DataImporter
            {
                Option = new DataImportOption
                {
                    SkipRows = Math.Max(0, skipRows),
                    ContinueOnInvalidRows = continueOnInvalidRows,
                },
            };
            importer.Subscribe(new ExportFeedbackObserver(onFeedback));

            var (success, validateResult) = await importer.Import(
                interpreter, table, sourceFileInfo, mappings, cancellationToken);

            result.ValidateResultDetail = validateResult;

            if (success)
            {
                result.SkippedRowCount = validateResult?.Rows?.Count(r => !r.IsValid) ?? 0;
                result.IsSuccess = true;
                result.Message = result.SkippedRowCount > 0
                    ? $"导入完成（跳过 {result.SkippedRowCount} 个错误行）。"
                    : "导入成功。";
                onFeedback?.Invoke(result.Message);
            }
            else
            {
                result.IsSuccess = false;
                var invalidCount = validateResult?.Rows?.Count(r => !r.IsValid) ?? 0;
                result.Message = validateResult != null && invalidCount > 0
                    ? $"导入失败：数据校验未通过（{invalidCount} 行存在错误）。"
                    : validateResult?.IsValid == false
                        ? $"导入失败：数据校验未通过（共 {validateResult.Rows?.Count ?? 0} 行待检查）。"
                        : "导入失败：" + (importer.LastErrorMessage ?? "未知错误，请检查日志。");
                onFeedback?.Invoke(result.Message);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result.IsCancelled = true;
            result.Message = "导入已取消，未提交导入数据。";
            onFeedback?.Invoke(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            result.Message = $"导入失败：{ex.Message}";
            onFeedback?.Invoke(result.Message);
            return result;
        }
    }

    public async Task<FilePreviewResult> PreviewFileAsync(
        string filePath,
        bool firstRowIsColumnName = true,
        string? encodingName = null,
        CancellationToken cancellationToken = default)
    {
        var result = new FilePreviewResult();

        try
        {
            var extension = Path.GetExtension(filePath).ToLowerInvariant();
            var info = new SourceFileInfo
            {
                FilePath = filePath,
                FirstRowIsColumnName = firstRowIsColumnName,
                EncodingName = encodingName ?? string.Empty,
            };

            BaseReader reader = extension switch
            {
                ".csv" => new CsvReader(info),
                ".xlsx" => new ExcelReader(info),
                ".json" => new JsonDataReader(info),
                ".xml" => new XmlDataReader(info),
                _ => throw new NotSupportedException($"不支持的预览文件类型：{extension}"),
            };

            // 大文件（>20MB）只读表头，避免预览时全量加载。
            bool onlyHeader = new FileInfo(filePath).Length > 20 * 1024 * 1024;

            var readResult = reader.Read(onlyReadHeader: onlyHeader);

            result.Columns.AddRange(readResult.GetColumnNames());

            if (!onlyHeader && readResult.Data is not null)
            {
                result.TotalRows = readResult.Data.Count;

                foreach (var row in readResult.Data.OrderBy(kv => kv.Key).Take(5))
                {
                    var values = new List<string>();
                    for (int i = 0; i < result.Columns.Count; i++)
                    {
                        values.Add(row.Value.TryGetValue(i, out var value) ? value?.ToString() ?? string.Empty : string.Empty);
                    }
                    result.SampleRows.Add(values);
                }
            }

            result.IsSuccess = result.Columns.Count > 0;
            if (!result.IsSuccess)
            {
                result.Message = "未能从文件中解析出列信息。";
            }
            else if (onlyHeader)
            {
                result.Message = "文件较大，仅预览列名。";
            }
        }
        catch (Exception ex)
        {
            result.Message = $"读取文件失败：{ex.Message}";
        }

        return result;
    }

    private static bool UnsupportedCatalogIdentifier(string? identifier)
        => identifier?.IndexOfAny(new[] { '\'', '\\' }) >= 0;

    private static ExportFileType ParseExportFileType(string format)
        => format?.Trim().ToUpperInvariant() switch
        {
            "CSV" => ExportFileType.CSV,
            "SQL" => ExportFileType.SQL,
            "JSON" => ExportFileType.JSON,
            "XML" => ExportFileType.XML,
            _ => ExportFileType.EXCEL,
        };

    private DbInterpreter CreateInterpreter(ConnectionItem connection)
    {
        var dbType = ParseDatabaseType(connection.DatabaseType);

        var connectionInfo = ConnectionHelper.ToConnectionInfo(connection);

        var option = new DbInterpreterOption
        {
            ObjectFetchMode = DatabaseObjectFetchMode.Simple,
            ShowTextForGeometry = true,
            AllowSqlServerDefaultDatabaseFallback = false,
            ThrowExceptionWhenErrorOccurs = true,
        };

        return DbInterpreterHelper.GetDbInterpreter(dbType, connectionInfo, option);
    }

    private ConnectionItem? FindConnection(string connectionName)
        => _connectionService.GetConnections().FirstOrDefault(c =>
            string.Equals(c.Name, connectionName, StringComparison.OrdinalIgnoreCase));

    private static DatabaseType ParseDatabaseType(string databaseType)
    {
        if (Enum.TryParse<DatabaseType>(databaseType, true, out var type))
            return type;
        return DatabaseType.Unknown;
    }

    /// <summary>反馈观察者：将核心库 <see cref="FeedbackInfo"/> 转发到回调日志。</summary>
    private sealed class ExportFeedbackObserver : IObserver<FeedbackInfo>
    {
        private readonly Action<string>? _onFeedback;

        public ExportFeedbackObserver(Action<string>? onFeedback)
        {
            _onFeedback = onFeedback;
        }

        public void OnCompleted() { }

        public void OnError(Exception error)
            => _onFeedback?.Invoke($"错误：{error.Message}");

        public void OnNext(FeedbackInfo value)
        {
            if (string.IsNullOrWhiteSpace(value.Message))
                return;
            _onFeedback?.Invoke(value.Message);
        }
    }
}

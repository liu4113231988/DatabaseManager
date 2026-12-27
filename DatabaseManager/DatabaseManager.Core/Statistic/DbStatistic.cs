using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using DatabaseManager.Core.Model;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseManager.Core
{
    public class DbStatistic
    {
        protected DatabaseType databaseType;
        protected ConnectionInfo connectionInfo;
        private IObserver<FeedbackInfo> observer;

        public DbStatistic(DatabaseType databaseType, ConnectionInfo connectionInfo)
        {
            this.databaseType = databaseType;
            this.connectionInfo = connectionInfo;
        }

        public void Subscribe(IObserver<FeedbackInfo> observer)
        {
            this.observer = observer;
        }

        private DbInterpreter NewInterpreter() => DbInterpreterHelper.GetDbInterpreter(databaseType, connectionInfo,
            new DbInterpreterOption { ObjectFetchMode = DatabaseObjectFetchMode.Simple, ThrowExceptionWhenErrorOccurs = true, AllowSqlServerDefaultDatabaseFallback = false, QuoteAndQualifyExportIdentifiers = true });

        public virtual async Task<IEnumerable<TableRecordCount>> CountTableRecords(CancellationToken cancellationToken = default)
        {
            var results = new List<TableRecordCount>();
            var interpreter = NewInterpreter();
            using var connection = interpreter.CreateConnection();
            FeedbackInfo("读取表目录...");
            var tables = await interpreter.GetTablesAsync(connection);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var table in tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = interpreter.GetQuotedDbObjectNameWithSchema(table);
                FeedbackInfo($"统计 {name} ({results.Count + 1}/{tables.Count})");
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {(databaseType == DatabaseType.SqlServer ? "COUNT_BIG" : "COUNT")}(1) FROM {name}";
                if (connection.State == System.Data.ConnectionState.Closed) await connection.OpenAsync(cancellationToken);
                var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
                results.Add(new TableRecordCount { Schema = table.Schema, TableName = table.Name, RecordCount = count });
            }
            cancellationToken.ThrowIfCancellationRequested();
            return results;
        }

        public virtual async Task<IEnumerable<TableColumnContentMaxLength>> GetTableColumnContentLengths(
            SchemaInfoFilter filter = null, CancellationToken cancellationToken = default)
        {
            var results = new List<TableColumnContentMaxLength>();
            var interpreter = NewInterpreter();
            using var connection = interpreter.CreateConnection();
            var tables = await interpreter.GetTablesAsync(connection, filter);
            foreach (var table in tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = interpreter.GetQuotedDbObjectNameWithSchema(table);
                var columns = await interpreter.GetTableColumnsAsync(connection, new SchemaInfoFilter { Schema = table.Schema, TableNames = [table.Name] });
                foreach (var column in columns.Where(c => DataTypeHelper.IsCharType(c.DataType, databaseType == DatabaseType.Sqlite)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var columnName = interpreter.GetQuotedString(column.Name);
                    FeedbackInfo($"统计 {name}.{columnName} 最大长度");
                    using var command = connection.CreateCommand();
                    command.CommandText = $"SELECT {interpreter.StringCheckNullFunctionName}(MAX({interpreter.StringLengthFunctionName}({columnName})),0) FROM {name}";
                    if (connection.State == System.Data.ConnectionState.Closed) await connection.OpenAsync(cancellationToken);
                    int length = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
                    results.Add(new TableColumnContentMaxLength { Schema = table.Schema, TableName = table.Name, ColumnName = column.Name, ContentMaxLength = length });
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return results;
        }

        public void Feedback(FeedbackInfoType infoType, string message)
        {
            FeedbackInfo info = new FeedbackInfo() { Owner = this, InfoType = infoType, Message = StringHelper.ToSingleEmptyLine(message) };

            this.Feedback(info);
        }

        public void Feedback(FeedbackInfo info)
        {
            if (this.observer != null)
            {
                FeedbackHelper.Feedback(this.observer, info);
            }
        }

        public void FeedbackInfo(string message)
        {
            this.Feedback(FeedbackInfoType.Info, message);
        }

        public void FeedbackError(string message, bool skipError = false)
        {
            this.Feedback(new FeedbackInfo() { InfoType = FeedbackInfoType.Error, Message = message, IgnoreError = skipError });
        }
    }
}

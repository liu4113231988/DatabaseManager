﻿using DatabaseConverter.Model;
using DatabaseConverter.Profile;
using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using DatabaseInterpreter.Utility;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DatabaseConverter.Core
{
    public partial class DbConverter : IDisposable
    {
        private bool hasError = false;
        private bool isBusy = false;
        private IObserver<FeedbackInfo> observer;
        private DbTransaction transaction = null;
        private DatabaseObject translateDbObject = null;

        public bool HasError => this.hasError;
        public TargetWriteOutcome TargetOutcome { get; private set; }
        private bool guaranteesTransactionalTarget;
        private bool commitAttempted;
        public bool IsBusy => this.isBusy;
        public readonly string TableDataSyncProgressMessagePrefixFormat = "Table \"{0}\":";

        public DbConveterInfo Source { get; set; }
        public DbConveterInfo Target { get; set; }

        public DbConverterOption Option { get; set; } = new DbConverterOption();

        public event FeedbackHandler OnFeedback;

        public DbConverter(DbConveterInfo source, DbConveterInfo target)
        {
            this.Source = source;
            this.Target = target;
        }

        public DbConverter(DbConveterInfo source, DbConveterInfo target, DbConverterOption option)
        {
            this.Source = source;
            this.Target = target;

            if (option != null)
            {
                this.Option = option;
            }
        }

        public void Subscribe(IObserver<FeedbackInfo> observer)
        {
            this.observer = observer;
        }

        public Task<DbConvertResult> Translate(DatabaseObject dbObject, CancellationToken cancellationToken)
        {
            this.translateDbObject = dbObject;

            SchemaInfo schemaInfo = SchemaInfoHelper.GetSchemaInfoByDbObject(dbObject);

            return this.InternalConvert(cancellationToken, schemaInfo, dbObject.Schema);
        }

        public Task<DbConvertResult> Convert(CancellationToken cancellationToken, SchemaInfo schemaInfo = null, string schema = null, SchemaInfo targetSchemaInfo = null, bool useExactSourceSchema = false)
        {
            return this.InternalConvert(cancellationToken, schemaInfo, schema, targetSchemaInfo, useExactSourceSchema);
        }

        private static IEnumerable<DatabaseObject> GetTopLevelObjects(SchemaInfo schema) =>
            schema.Tables.Cast<DatabaseObject>().Concat(schema.Views).Concat(schema.Functions).Concat(schema.Procedures)
                .Concat(schema.TableTriggers).Concat(schema.Sequences).Concat(schema.UserDefinedTypes);

        private static IEnumerable<string> GetPlannedSchemas(SchemaInfo schema) =>
            GetTopLevelObjects(schema).Select(item => item.Schema).Where(name => !string.IsNullOrEmpty(name)).Distinct();

        private static bool PreviewMatchesScope(SchemaInfo source, SchemaInfo preview, List<SchemaMappingInfo> mappings)
        {
            static (Type Type, string Schema, string Name, string Parent, string Signature) Key(DatabaseObject obj, string schema) =>
                (obj.GetType(), schema ?? "", obj.Name, (obj as TableTrigger)?.TableName ?? "",
                    (obj as ScriptDbObject)?.IdentitySignature ?? "");

            var expected = GetTopLevelObjects(source).Select(o => Key(o, SchemaInfoHelper.GetMappedSchema(o.Schema, mappings) ?? o.Schema))
                .GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
            var actual = GetTopLevelObjects(preview).Select(o => Key(o, o.Schema)).GroupBy(k => k).ToArray();
            return expected.Count == actual.Length && actual.All(g => expected.TryGetValue(g.Key, out var count) && count == g.Count());
        }

        private async Task<DbConvertResult> InternalConvert(CancellationToken cancellationToken, SchemaInfo schemaInfo = null, string schema = null, SchemaInfo targetSchemaInfo = null, bool useExactSourceSchema = false)
        {
            this.isBusy = false;
            this.hasError = false;
            this.transaction = null;
            this.TargetOutcome = TargetWriteOutcome.NotAttempted;
            this.guaranteesTransactionalTarget = false;
            this.commitAttempted = false;
            cancellationToken.ThrowIfCancellationRequested();

            DbConvertResult result = new DbConvertResult();

            bool hasTargetSchemaInfo = targetSchemaInfo != null;

            bool continuedWhenErrorOccured = false;

            GenerateScriptMode mode = this.Option.GenerateScriptMode;

            bool schemaModeOnly = mode == GenerateScriptMode.Schema;
            bool dataModeOnly = mode == GenerateScriptMode.Data;

            bool onlyForTranslate = this.Option.OnlyForTranslate;
            bool onlyForTableCopy = this.Option.OnlyForTableCopy;
            bool executeScriptOnTargetServer = this.Option.ExecuteScriptOnTargetServer;

            DbInterpreter sourceDbInterpreter = this.Source.DbInterpreter;
            DbInterpreter targetDbInterpreter = this.Target.DbInterpreter;

            sourceDbInterpreter.Subscribe(this.observer);
            targetDbInterpreter.Subscribe(this.observer);

            var sourceDbType = sourceDbInterpreter.DatabaseType;
            var targetDbType = targetDbInterpreter.DatabaseType;

            if (sourceDbType != targetDbType &&
                (sourceDbType is DatabaseType.KingbaseES or DatabaseType.DuckDB or DatabaseType.DM ||
                 targetDbType is DatabaseType.KingbaseES or DatabaseType.DuckDB or DatabaseType.DM))
            {
                result.InfoType = DbConvertResultInfoType.Error;
                result.Message = $"Cross-engine conversion is not verified for {sourceDbType} → {targetDbType}.";
                return result;
            }

            var sourceInterpreterOption = sourceDbInterpreter.Option;
            var targetInterpreterOption = targetDbInterpreter.Option;

            sourceInterpreterOption.BulkCopy = this.Option.BulkCopy;
            sourceInterpreterOption.GetTableAllObjects = false;
            targetInterpreterOption.GetTableAllObjects = false;
            targetInterpreterOption.TableScriptsGenerateOption.ExecuteScriptOnServer = executeScriptOnTargetServer;

            targetInterpreterOption.ObjectFetchMode = DatabaseObjectFetchMode.Simple;

            this.isBusy = true;

            #region Schema filter

            DatabaseObjectType databaseObjectType = (DatabaseObjectType)Enum.GetValues(typeof(DatabaseObjectType)).Cast<int>().Sum();

            if (schemaInfo != null && !sourceInterpreterOption.GetTableAllObjects
                && (schemaInfo.TableTriggers == null || schemaInfo.TableTriggers.Count == 0))
            {
                databaseObjectType = databaseObjectType ^ DatabaseObjectType.Trigger;
            }

            if (this.Source.DatabaseObjectType != DatabaseObjectType.None)
            {
                databaseObjectType = databaseObjectType & this.Source.DatabaseObjectType;
            }

            if (this.Target.DbInterpreter.Option.TableScriptsGenerateOption.GenerateConstraint == false)
            {
                databaseObjectType = databaseObjectType ^ DatabaseObjectType.Constraint;
            }

            SchemaInfoFilter filter = new SchemaInfoFilter() { Strict = true, DatabaseObjectType = databaseObjectType };

            if (schema != null)
            {
                filter.Schema = schema;
            }

            SchemaInfoHelper.SetSchemaInfoFilterValues(filter, schemaInfo);

            #endregion

            // The whitelist is already hydrated and filtered by full identity.
            // Re-querying by bare names would reintroduce same-name objects.
            SchemaInfo sourceSchemaInfo = useExactSourceSchema
                ? (schemaInfo ?? throw new ArgumentNullException(nameof(schemaInfo)))
                : await sourceDbInterpreter.GetSchemaInfoAsync(filter);

            if (this.hasError)
            {
                result.InfoType = DbConvertResultInfoType.Error;
                result.Message = "Source database interpreter has error occured.";
                return result;
            }

            // Hold the source lock and reader on one session. A queued DDL lock
            // on another session must not block subsequent reads from our own guard.
            PostgresSourceGuard sourceGuard = null;
            if (sourceDbType == DatabaseType.Postgres && executeScriptOnTargetServer
                && !schemaModeOnly && !onlyForTranslate && !this.Option.NeedPreview && sourceSchemaInfo.Tables.Count > 0)
            {
                try
                {
                    sourceGuard = await LockPostgresSourceForTransferAsync(sourceDbInterpreter, sourceSchemaInfo, cancellationToken);
                }
                catch (SourceProjectionChangedException ex)
                {
                    result.RequiresNewPreview = SchemaInfoHelper.GetMigrationPreviewStamp(targetSchemaInfo) != null;
                    return ColumnMappingError(result, ex.Message);
                }
                catch (NotSupportedException ex)
                {
                    return ColumnMappingError(result, ex.Message);
                }
            }

            using var sourceGuardLifetime = sourceGuard;
            sourceSchemaInfo.TableColumns = DbObjectHelper.ResortTableColumns(sourceSchemaInfo.Tables, sourceSchemaInfo.TableColumns);

            SchemaInfo diagnosticSourceSchema = sourceSchemaInfo;
            // Take the stamp before translation normalizes or rewrites source metadata.
            string expectedPreviewStamp = SchemaInfoHelper.GetMigrationPreviewStamp(targetSchemaInfo);
            bool validatePreview = expectedPreviewStamp != null;
            bool stampPreview = this.Option.NeedPreview && !hasTargetSchemaInfo && !dataModeOnly;
            string shape = validatePreview || stampPreview
                ? SchemaInfoHelper.GetMigrationShapeStamp(sourceSchemaInfo) : null;

            #region User defined type handle
            List<UserDefinedType> utypes = new List<UserDefinedType>();

            if (!dataModeOnly)
            {
                if (sourceDbType != targetDbType)
                {
                    utypes = await sourceDbInterpreter.GetUserDefinedTypesAsync();

                    if (this.Option.UseOriginalDataTypeIfUdtHasOnlyOneAttr)
                    {
                        if (utypes != null && utypes.Count > 0)
                        {
                            var scalarUdtNames = utypes.Where(t => t.Attributes.Count == 1).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                            if (sourceSchemaInfo.TableColumns.Any(c => scalarUdtNames.Contains(c.DataType)))
                                diagnosticSourceSchema = SchemaInfoHelper.Clone(sourceSchemaInfo);

                            foreach (TableColumn column in sourceSchemaInfo.TableColumns)
                            {
                                UserDefinedType utype = utypes.FirstOrDefault(item => item.Name == column.DataType);

                                if (utype != null && utype.Attributes.Count == 1)
                                {
                                    var attr = utype.Attributes.First();

                                    column.DataType = attr.DataType;
                                    column.MaxLength = attr.MaxLength;
                                    column.Precision = attr.Precision;
                                    column.Scale = attr.Scale;
                                    column.IsUserDefined = false;
                                }
                            }
                        }
                    }
                }
            }

            #endregion

            var failureContext = new ConversionFailureContext(sourceDbInterpreter, diagnosticSourceSchema);
            if (!hasTargetSchemaInfo)
            {
                targetSchemaInfo = SchemaInfoHelper.Clone(sourceSchemaInfo);
                failureContext.TrackClone(diagnosticSourceSchema, targetSchemaInfo, fromSource: true);

                #region Table copy handle

                if (onlyForTableCopy)
                {
                    if (this.Source.TableNameMappings != null && this.Source.TableNameMappings.Count > 0)
                    {
                        SchemaInfoHelper.MapTableNames(targetSchemaInfo, this.Source.TableNameMappings);
                    }

                    if (this.Option.RenameTableChildren)
                    {
                        SchemaInfoHelper.RenameTableChildren(targetSchemaInfo);
                    }

                    if (this.Option.IgnoreNotSelfForeignKey)
                    {
                        targetSchemaInfo.TableForeignKeys = targetSchemaInfo.TableForeignKeys.Where(item => item.TableName == item.ReferencedTableName).ToList();
                    }
                }

                #endregion
            }

            DbScriptGenerator targetDbScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(targetDbInterpreter);

            #region Resolve Schema mappings

            bool createSchemas = !dataModeOnly && this.Option.CreateSchemaIfNotExists &&
                (targetDbType == DatabaseType.SqlServer || targetDbType == DatabaseType.Postgres || targetDbType == DatabaseType.KingbaseES);
            var mappings = this.Option.SchemaMappings;
            if (createSchemas && sourceDbType != DatabaseType.Sqlite)
            {
                var sourceSchemas = useExactSourceSchema ? GetPlannedSchemas(sourceSchemaInfo)
                    : (await sourceDbInterpreter.GetDatabaseSchemasAsync()).Select(item => item.Name);
                foreach (var sourceSchema in sourceSchemas)
                {
                    if (SchemaInfoHelper.GetMappedSchema(sourceSchema, mappings) == null)
                    {
                        mappings.Add(new SchemaMappingInfo
                        {
                            SourceSchema = sourceSchema,
                            TargetSchema = sourceSchema == sourceDbInterpreter.DefaultSchema ? targetDbInterpreter.DefaultSchema : sourceSchema
                        });
                    }
                }
            }

            if (mappings.Count == 0)
            {
                mappings.Add(new SchemaMappingInfo { SourceSchema = useExactSourceSchema ? sourceDbInterpreter.DefaultSchema : "", TargetSchema = targetDbInterpreter.DefaultSchema });
            }
            else if (sourceDbInterpreter.DefaultSchema != null && targetDbInterpreter.DefaultSchema != null &&
                     SchemaInfoHelper.GetMappedSchema(sourceDbInterpreter.DefaultSchema, mappings) == null)
            {
                mappings.Add(new SchemaMappingInfo
                {
                    SourceSchema = sourceDbInterpreter.DefaultSchema,
                    TargetSchema = targetDbInterpreter.DefaultSchema
                });
            }
            #endregion

            if (useExactSourceSchema && !dataModeOnly && sourceDbType == targetDbType
                && sourceSchemaInfo.Views.Cast<ScriptDbObject>().Concat(sourceSchemaInfo.Functions)
                    .Concat(sourceSchemaInfo.Procedures).Concat(sourceSchemaInfo.TableTriggers)
                    .FirstOrDefault(item =>
                        (SchemaInfoHelper.GetMappedSchema(item.Schema, mappings) ?? item.Schema) != item.Schema) is ScriptDbObject relocated)
            {
                // The same-engine translator does not rewrite raw routine/view/trigger DDL.
                this.FeedbackFailure(failureContext, relocated);
                return ColumnMappingError(result, $"Cannot rename the schema of {relocated.Schema}.{relocated.Name} in a same-engine migration. Keep its schema or migrate its DDL separately.");
            }

            if (useExactSourceSchema && hasTargetSchemaInfo && !PreviewMatchesScope(sourceSchemaInfo, targetSchemaInfo, mappings))
            {
                result.RequiresNewPreview = true;
                return ColumnMappingError(result, "Edited preview no longer matches the selected source objects. Generate the preview again.");
            }

            string currentPreviewStamp = validatePreview || stampPreview
                ? GetMigrationPreviewStamp(sourceDbInterpreter, targetDbInterpreter, shape, utypes, mappings)
                : null;
            if (validatePreview && !string.Equals(expectedPreviewStamp, currentPreviewStamp, StringComparison.Ordinal))
            {
                result.RequiresNewPreview = true;
                return ColumnMappingError(result, "源库结构、连接或映射在预览后已变化。请重新生成 Schema 预览并核对列和对象后再执行。");
            }

            if (hasTargetSchemaInfo)
                failureContext.TrackSuppliedSchema(targetSchemaInfo, targetDbType, mappings, this.Source.TableNameMappings);

            if (!hasTargetSchemaInfo)
            {
                SchemaInfoHelper.MapDatabaseObjectSchema(targetSchemaInfo, mappings);
                var collision = targetSchemaInfo.Tables.GroupBy(t => (t.Schema, t.Name)).FirstOrDefault(g => g.Count() > 1);
                if (collision != null)
                {
                    foreach (var table in collision)
                        this.FeedbackFailure(failureContext, failureContext.FindSource(table));
                    result.InfoType = DbConvertResultInfoType.Error;
                    result.Message = $"Multiple source tables map to {collision.Key.Schema}.{collision.Key.Name}; choose distinct target schemas or names.";
                    this.isBusy = false;
                    this.hasError = true;
                    return result;
                }

                #region Translate

                if (dataModeOnly)
                {
                    try
                    {
                        new ColumnTranslator(sourceDbInterpreter, targetDbInterpreter, targetSchemaInfo.TableColumns)
                        { Option = this.Option }.Translate();
                    }
                    catch (NotSupportedException ex)
                    {
                        if (ex is ColumnConversionException failure)
                            this.FeedbackFailure(failureContext, failureContext.FindSource(failure.Column, targetSchemaInfo));
                        return ColumnMappingError(result, ex.Message);
                    }
                }
                else
                {
                    TranslateEngine translateEngine = new TranslateEngine(sourceSchemaInfo, targetSchemaInfo, sourceDbInterpreter, targetDbInterpreter, this.Option);

                    translateEngine.ContinueWhenErrorOccurs = this.Option.ContinueWhenErrorOccurs || (!executeScriptOnTargetServer && !onlyForTranslate);

                    DatabaseObjectType translateDbObjectType = TranslateEngine.SupportDatabaseObjectType;

                    translateEngine.UserDefinedTypes = utypes;
                    translateEngine.FailureContext = failureContext;

                    translateEngine.Subscribe(this.observer);

                    try
                    {
                        await Task.Run(() => translateEngine.Translate(translateDbObjectType), cancellationToken);
                    }
                    catch (ColumnConversionException ex)
                    {
                        this.FeedbackFailure(failureContext, failureContext.FindSource(ex.Column, targetSchemaInfo));
                        return ColumnMappingError(result, ex.Message);
                    }

                    result.TranslateResults = translateEngine.TranslateResults;
                    result.TranslatedSchemaInfo = targetSchemaInfo;

                    if (translateEngine.ScriptFailureCount > 0)
                    {
                        result.InfoType = DbConvertResultInfoType.Error;
                        result.Message = $"{translateEngine.ScriptFailureCount} database object(s) could not be translated. No target changes were attempted; see the object diagnostics.";
                        this.hasError = true;
                        this.isBusy = false;
                        return result;
                    }

                    if (this.Option.NeedPreview)
                    {
                        SchemaInfoHelper.BindMigrationPreviewStamp(targetSchemaInfo, currentPreviewStamp);
                        this.isBusy = false;
                        return result;
                    }
                }

                #endregion
            }

            // Use the same target session for the preflight and the actual DDL/data.
            // Opening a second connection can see a different catalog through routing/failover.
            using DbConnection targetConnection = executeScriptOnTargetServer && !onlyForTranslate
                ? targetDbInterpreter.CreateConnection() : null;
            // Existing PostgreSQL targets must be inspected under the transaction
            // that will copy into them. Keep the explicit no-transaction mode unchanged.
            bool protectExistingPostgresTargets = targetConnection != null && targetDbType == DatabaseType.Postgres &&
                !schemaModeOnly && this.Option.UseTransaction && targetSchemaInfo.Tables.Count != 0 &&
                (dataModeOnly || DbInterpreter.Setting.NotCreateIfExists);
            using var postgresPreflightTransaction = protectExistingPostgresTargets
                ? await BeginPostgresTargetPreflightAsync(targetConnection, cancellationToken) : null;
            SchemaInfo ddlSchema = targetSchemaInfo;
            DatabaseObject preflightSource = null;
            try
            {
                var targetTables = targetSchemaInfo.Tables.ToLookup(t => MigrationColumnMap.TableKey(targetDbType, t.Schema, t.Name));
                var duplicate = targetTables.FirstOrDefault(group => group.Count() > 1);
                if (duplicate != null)
                {
                    foreach (var table in duplicate)
                        this.FeedbackFailure(failureContext, failureContext.FindSource(table));
                    throw new NotSupportedException($"Multiple tables map to {duplicate.Key.Schema}.{duplicate.Key.Name}.");
                }

                var duplicateColumn = targetSchemaInfo.TableColumns.GroupBy(c =>
                    (MigrationColumnMap.TableKey(targetDbType, c.Schema, c.TableName), Name:
                        targetDbType is DatabaseType.Sqlite or DatabaseType.MySql ? c.Name.ToUpperInvariant() : c.Name))
                    .FirstOrDefault(group => group.Count() > 1);
                if (duplicateColumn != null)
                {
                    preflightSource = failureContext.FindSource(duplicateColumn.First(), targetSchemaInfo);
                    throw new NotSupportedException($"Multiple columns map to {duplicateColumn.Key.Item1.Schema}.{duplicateColumn.Key.Item1.Name}.{duplicateColumn.Key.Name}.");
                }

                var existingTables = new HashSet<(string Schema, string Name)>();
                if (!onlyForTranslate && executeScriptOnTargetServer && targetSchemaInfo.Tables.Count != 0)
                {
                    // Source filters contain source schema/table names. Query the mapped target
                    // names instead, then select by exact qualified identity.
                    if (targetDbType == DatabaseType.MySql && targetSchemaInfo.Tables.Any(t =>
                        !string.Equals(t.Schema, targetDbInterpreter.DefaultSchema, StringComparison.Ordinal)))
                        throw new NotSupportedException("Select a connection to the mapped MySQL database before converting; its catalog is scoped to that database.");
                    if (targetConnection.State != ConnectionState.Open)
                        await targetConnection.OpenAsync(cancellationToken);
                    var groups = targetSchemaInfo.Tables.GroupBy(t => targetDbType == DatabaseType.Oracle ? t.Schema : null);
                    var targetFilters = groups.Select(group => new SchemaInfoFilter
                    {
                        Schema = group.Key,
                        TableNames = group.Select(t => t.Name).Distinct(StringComparer.Ordinal).ToArray(),
                    }).ToArray();
                    targetInterpreterOption.ObjectFetchMode = DatabaseObjectFetchMode.Details;
                    try
                    {
                        // PostgreSQL uses one namespace for relations of several types, not
                        // just the BASE TABLE entries visible in information_schema.
                        string databaseName = targetConnection.Database;
                        if (targetDbType == DatabaseType.Postgres)
                        {
                            databaseName = await RequirePostgresTargetDatabaseAsync(targetConnection,
                                targetDbInterpreter.ConnectionInfo.Database, cancellationToken);
                            var relations = await ReadPostgresTargetRelationsAsync(targetConnection,
                                targetTables.Select(group => group.Key).ToArray(), cancellationToken);
                            if (postgresPreflightTransaction != null)
                            {
                                await ProtectPostgresTargetTablesAsync(targetConnection, postgresPreflightTransaction,
                                    relations.Where(r => r.Kind is "r" or "p").ToArray(), cancellationToken);
                            }
                            foreach (var relation in relations)
                            {
                                if (relation.Kind is "r" or "p")
                                    existingTables.Add(relation.Key);
                                else
                                {
                                    preflightSource = failureContext.FindSource(targetTables[relation.Key].First());
                                    throw new NotSupportedException($"Target object {relation.Key.Schema}.{relation.Key.Name} already exists as {DescribePostgresRelation(relation.Kind)} in database '{databaseName}'. No objects were overwritten.");
                                }
                            }
                        }
                        else
                        {
                            foreach (var filterForTarget in targetFilters)
                                existingTables.UnionWith((await targetDbInterpreter.GetTablesAsync(targetConnection, filterForTarget))
                                    .Select(t => MigrationColumnMap.TableKey(targetDbType, t.Schema, t.Name)));
                            existingTables.IntersectWith(targetTables.Select(group => group.Key));
                        }

                        if (!dataModeOnly && !DbInterpreter.Setting.NotCreateIfExists && existingTables.Count != 0)
                        {
                            var first = existingTables.OrderBy(t => t.Schema, StringComparer.Ordinal)
                                .ThenBy(t => t.Name, StringComparer.Ordinal).First();
                            preflightSource = failureContext.FindSource(targetTables[first].FirstOrDefault());
                            throw new NotSupportedException($"Target table {first.Schema}.{first.Name} already exists in database '{databaseName}' ({existingTables.Count} selected table(s) already exist). No changes were made by this run. Refresh the target catalog; an earlier non-transactional run may have left tables behind. Use data-only mode only if the target structure is complete and ready for data.");
                        }
                        if (!schemaModeOnly && existingTables.Count != 0)
                        {
                            var existingColumns = new SchemaInfo();
                            foreach (var filterForTarget in targetFilters)
                                existingColumns.TableColumns.AddRange(await targetDbInterpreter.GetTableColumnsAsync(targetConnection, filterForTarget));
                            var translator = new ColumnTranslator(sourceDbInterpreter, targetDbInterpreter, Array.Empty<TableColumn>());
                            foreach (var table in targetSchemaInfo.Tables.Where(t => existingTables.Contains(MigrationColumnMap.TableKey(targetDbType, t.Schema, t.Name))))
                            {
                                preflightSource = failureContext.FindSource(table);
                                var expected = MigrationColumnMap.ColumnsFor(targetSchemaInfo, targetDbType, table);
                                var actual = MigrationColumnMap.ColumnsFor(existingColumns, targetDbType, table);
                                foreach (var (wanted, found) in MigrationColumnMap.Pair(expected, actual, $"{table.Schema}.{table.Name}"))
                                {
                                    if (!MigrationColumnMap.IsGenerated(found))
                                        translator.RequireCompatibleDestination(wanted, found);
                                    DataTypeHelper.SetDataTypeInfoToTableColumn(DataTypeHelper.GetDataTypeInfoByTableColumn(found), wanted);
                                    wanted.Order = found.Order;
                                    wanted.IsIdentity = found.IsIdentity;
                                    wanted.ComputeExp = found.ComputeExp;
                                    wanted.IsGeneratedAlways = found.IsGeneratedAlways;
                                    wanted.DataTypeSchema = found.DataTypeSchema;
                                    wanted.IsUserDefined = found.IsUserDefined;
                                }
                                var expectedNames = expected.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                                var required = actual.FirstOrDefault(c => !expectedNames.Contains(c.Name) && !c.IsNullable &&
                                    !c.IsIdentity && !MigrationColumnMap.IsGenerated(c) && string.IsNullOrWhiteSpace(c.DefaultValue));
                                if (required != null)
                                    throw new NotSupportedException($"Required target column {table.Schema}.{table.Name}.{required.Name} has no source value or default.");
                                preflightSource = null;
                            }
                        }
                    }
                    finally { targetInterpreterOption.ObjectFetchMode = DatabaseObjectFetchMode.Simple; }
                }

                if (!dataModeOnly && !onlyForTranslate && executeScriptOnTargetServer && targetDbType == DatabaseType.Postgres)
                {
                    var planned = targetSchemaInfo.Views.Cast<DatabaseObject>().Concat(targetSchemaInfo.Sequences)
                        .ToLookup(o => (o.Schema, o.Name));
                    if (planned.Count != 0)
                    {
                        if (targetConnection.State != ConnectionState.Open)
                            await targetConnection.OpenAsync(cancellationToken);
                        string databaseName = await RequirePostgresTargetDatabaseAsync(targetConnection,
                            targetDbInterpreter.ConnectionInfo.Database, cancellationToken);
                        foreach (var relation in await ReadPostgresTargetRelationsAsync(targetConnection,
                            planned.Select(g => g.Key).ToArray(), cancellationToken))
                        {
                            var item = planned[relation.Key].First();
                            bool sameKind = (item is View && relation.Kind == "v") || (item is Sequence && relation.Kind == "S");
                            if (DbInterpreter.Setting.NotCreateIfExists && sameKind)
                                continue;
                            preflightSource = failureContext.FindSource(item);
                            throw new NotSupportedException($"Target object {relation.Key.Schema}.{relation.Key.Name} already exists as {DescribePostgresRelation(relation.Kind)} in database '{databaseName}'. No objects were overwritten.");
                        }
                    }
                }

                // Validate the entire transfer plan before executing the first CREATE or INSERT.
                if (!onlyForTranslate && !schemaModeOnly)
                {
                    foreach (var sourceTable in sourceSchemaInfo.Tables)
                    {
                        preflightSource = failureContext.FindOriginal(sourceTable);
                        var key = MigrationColumnMap.TableKey(targetDbType,
                            SchemaInfoHelper.GetMappedSchema(sourceTable.Schema, mappings) ?? sourceTable.Schema,
                            GetMappedTableName(sourceTable.Name, this.Source.TableNameMappings));
                        var table = targetTables[key].SingleOrDefault()
                            ?? throw new NotSupportedException($"Target table {key.Schema}.{key.Name} is missing from the conversion plan.");
                        if (dataModeOnly && executeScriptOnTargetServer && !existingTables.Contains(key))
                            throw new NotSupportedException($"Target table {key.Schema}.{key.Name} does not exist. Create its structure first.");
                        var pairs = MigrationColumnMap.Pair(MigrationColumnMap.ColumnsFor(sourceSchemaInfo, sourceDbType, sourceTable),
                            MigrationColumnMap.ColumnsFor(targetSchemaInfo, targetDbType, table), $"{table.Schema}.{table.Name}");
                        var identity = pairs.FirstOrDefault(pair => pair.Target.IsIdentity).Target;
                        if (identity != null && targetDbType == DatabaseType.SqlServer &&
                            (!this.Option.BulkCopy || !executeScriptOnTargetServer))
                            throw new NotSupportedException($"The mapping to {table.Schema}.{table.Name}.{identity.Name} must preserve identity values. Use SQL Server bulk copy, or prepare a target column without identity.");
                        if (identity != null && targetDbType == DatabaseType.Oracle &&
                            pairs.Any(pair => pair.Target.IsIdentity && pair.Target.IsGeneratedAlways))
                            throw new NotSupportedException($"Target table {table.Schema}.{table.Name} has a GENERATED ALWAYS identity. Copying would regenerate source keys; use a BY DEFAULT identity target.");
                        preflightSource = null;
                    }
                }

                if (!dataModeOnly && existingTables.Count != 0)
                {
                    // Skip only mapped existing tables in the DDL, not their source data or
                    // columns. This also keeps foreign keys from new tables to existing tables.
                    ddlSchema = SchemaInfoHelper.Clone(targetSchemaInfo);
                    failureContext.TrackClone(targetSchemaInfo, ddlSchema, fromSource: false);
                    bool IsExisting(TableChild child) => existingTables.Contains(
                        MigrationColumnMap.TableKey(targetDbType, child.Schema, child.TableName));
                    ddlSchema.Tables.RemoveAll(t => existingTables.Contains(MigrationColumnMap.TableKey(targetDbType, t.Schema, t.Name)));
                    ddlSchema.TableColumns.RemoveAll(IsExisting);
                    ddlSchema.TablePrimaryKeys.RemoveAll(IsExisting);
                    ddlSchema.TableForeignKeys.RemoveAll(IsExisting);
                    ddlSchema.TableIndexes.RemoveAll(IsExisting);
                    ddlSchema.TableConstraints.RemoveAll(IsExisting);
                    if (!useExactSourceSchema)
                        ddlSchema.TableTriggers.RemoveAll(t => existingTables.Contains(MigrationColumnMap.TableKey(targetDbType, t.Schema, t.TableName)));
                }

                if (!dataModeOnly && !onlyForTranslate && !onlyForTableCopy && executeScriptOnTargetServer && DbInterpreter.Setting.NotCreateIfExists)
                {
                    if (ReferenceEquals(ddlSchema, targetSchemaInfo))
                    {
                        ddlSchema = SchemaInfoHelper.Clone(targetSchemaInfo);
                        failureContext.TrackClone(targetSchemaInfo, ddlSchema, fromSource: false);
                    }
                    bool useRoutineSignature = useExactSourceSchema && sourceDbType == DatabaseType.Postgres
                        && targetDbType == DatabaseType.Postgres;
                    void RemoveFound<T>(List<T> planned, List<T> actual) where T : DatabaseObject
                    {
                        string Signature(DatabaseObject o) => useRoutineSignature ? (o as ScriptDbObject)?.IdentitySignature : null;
                        var keys = actual.Select(o => (MigrationColumnMap.TableKey(targetDbType, o.Schema, o.Name), Signature(o))).ToHashSet();
                        planned.RemoveAll(o => keys.Contains((MigrationColumnMap.TableKey(targetDbType, o.Schema, o.Name), Signature(o))));
                    }
                    if (targetConnection.State != ConnectionState.Open)
                        await targetConnection.OpenAsync(cancellationToken);
                    if (ddlSchema.Views.Count != 0)
                        RemoveFound(ddlSchema.Views, await targetDbInterpreter.GetViewsAsync(targetConnection, new SchemaInfoFilter
                        { ViewNames = ddlSchema.Views.Select(o => o.Name).Distinct().ToArray() }));
                    if (ddlSchema.Sequences.Count != 0)
                        RemoveFound(ddlSchema.Sequences, await targetDbInterpreter.GetSequencesAsync(targetConnection, new SchemaInfoFilter
                        { SequenceNames = ddlSchema.Sequences.Select(o => o.Name).Distinct().ToArray() }));
                    if (ddlSchema.UserDefinedTypes.Count != 0)
                        RemoveFound(ddlSchema.UserDefinedTypes, await targetDbInterpreter.GetUserDefinedTypesAsync(targetConnection, new SchemaInfoFilter
                        { UserDefinedTypeNames = ddlSchema.UserDefinedTypes.Select(o => o.Name).Distinct().ToArray() }));
                    if (ddlSchema.Functions.Count != 0)
                        RemoveFound(ddlSchema.Functions, await targetDbInterpreter.GetFunctionsAsync(targetConnection, new SchemaInfoFilter
                        { FunctionNames = ddlSchema.Functions.Select(o => o.Name).Distinct().ToArray(), UseStableRoutineIdentity = useRoutineSignature }));
                    if (ddlSchema.Procedures.Count != 0)
                        RemoveFound(ddlSchema.Procedures, await targetDbInterpreter.GetProceduresAsync(targetConnection, new SchemaInfoFilter
                        { ProcedureNames = ddlSchema.Procedures.Select(o => o.Name).Distinct().ToArray(), UseStableRoutineIdentity = useRoutineSignature }));
                }
                if (!dataModeOnly && !onlyForTranslate && !onlyForTableCopy && executeScriptOnTargetServer && targetDbType == DatabaseType.Postgres)
                {
                    // Use the original plan so skipped tables remain valid dependencies and
                    // the dependency order can be applied to the effective DDL separately.
                    var issues = await CheckPostgresMigrationDependenciesCoreAsync(sourceDbInterpreter, targetDbInterpreter,
                        targetConnection, targetSchemaInfo, cancellationToken);
                    if (issues.Count > 0)
                        throw new NotSupportedException($"Target dependencies are missing or unsafe. No target changes were made.{Environment.NewLine}{string.Join(Environment.NewLine, issues)}");
                    if (!ReferenceEquals(ddlSchema, targetSchemaInfo))
                    {
                        var rank = targetSchemaInfo.Views.Select((view, index) => (view, index))
                            .ToLookup(item => (item.view.Schema, item.view.Name), item => item.index);
                        ddlSchema.Views = ddlSchema.Views.OrderBy(v => rank[(v.Schema, v.Name)].FirstOrDefault()).ToList();
                    }
                }

                if (!dataModeOnly && !onlyForTranslate && ScriptObjects(ddlSchema).Any())
                {
                    if (ReferenceEquals(ddlSchema, targetSchemaInfo))
                    {
                        ddlSchema = SchemaInfoHelper.Clone(targetSchemaInfo);
                        failureContext.TrackClone(targetSchemaInfo, ddlSchema, fromSource: false);
                    }
                    foreach (var item in ScriptObjects(ddlSchema))
                    {
                        preflightSource = failureContext.FindSource(item);
                        MakeMigrationScriptCreateOnly(item);
                    }
                    preflightSource = null;
                }
            }
            catch (NotSupportedException ex)
            {
                this.FeedbackFailure(failureContext, preflightSource);
                return ColumnMappingError(result, ex.Message);
            }

            #region Handle names of primary key and index

            if (!dataModeOnly && ddlSchema.Tables.Any())
            {
                if (this.Option.EnsurePrimaryKeyNameUnique)
                {
                    SchemaInfoHelper.EnsurePrimaryKeyNameUnique(ddlSchema);

                    if (sourceDbType == DatabaseType.MySql)
                    {
                        SchemaInfoHelper.ForceRenameMySqlPrimaryKey(ddlSchema);
                    }
                }

                if (this.Option.EnsureIndexNameUnique)
                {
                    SchemaInfoHelper.EnsureIndexNameUnique(ddlSchema);
                }
            }

            #endregion

            bool generateIdentity = targetInterpreterOption.TableScriptsGenerateOption.GenerateIdentity;

            string script = "";

            DataTransferErrorProfile dataErrorProfile = null;

            Script currentScript = null;

            {
                DbConnection dbConnection = targetConnection;
                ScriptBuilder scriptBuilder = null;

                if (!dataModeOnly)
                {
                    #region Oracle name length of low database version handle
                    if (targetDbType == DatabaseType.Oracle)
                    {
                        if (!onlyForTranslate)
                        {
                            if (executeScriptOnTargetServer)
                            {
                                string serverVersion = targetDbInterpreter.ConnectionInfo?.ServerVersion;
                                bool isLowDbVersion = !string.IsNullOrEmpty(serverVersion) ? targetDbInterpreter.IsLowDbVersion() : targetDbInterpreter.IsLowDbVersion(dbConnection);

                                if (isLowDbVersion)
                                {
                                    SchemaInfoHelper.RistrictNameLength(ddlSchema, 30);
                                }
                            }
                        }
                    }
                    #endregion

                    try
                    {
                        scriptBuilder = targetDbScriptGenerator.GenerateSchemaScripts(ddlSchema);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        this.FeedbackFailure(failureContext, failureContext.FindSource(targetDbScriptGenerator.CurrentTable));
                        throw;
                    }

                    if (onlyForTranslate)
                    {
                        if (!(this.translateDbObject is ScriptDbObject)) //script db object uses script translator which uses event to feed back to ui.
                        {
                            result.TranslateResults.Add(new TranslateResult() { DbObjectType = DbObjectHelper.GetDatabaseObjectType(this.translateDbObject), DbObjectName = this.translateDbObject.Name, Data = scriptBuilder.ToString() });
                        }
                    }
                }

                if (onlyForTranslate)
                {
                    result.InfoType = DbConvertResultInfoType.Information;
                    result.Message = "Translate has finished";

                    return result;
                }

                if (executeScriptOnTargetServer)
                {
                    if (dbConnection.State != ConnectionState.Open)
                    {
                        await dbConnection.OpenAsync(cancellationToken);
                    }
                }

                var schemasToCreate = createSchemas && executeScriptOnTargetServer
                    ? (useExactSourceSchema ? GetPlannedSchemas(ddlSchema) : mappings.Select(item => item.TargetSchema))
                        .Where(name => !string.IsNullOrEmpty(name)).Distinct()
                        .Except((await targetDbInterpreter.GetDatabaseSchemasAsync(dbConnection)).Select(item => item.Name))
                        .ToList()
                    : new List<string>();

                using var lateTargetTransaction = postgresPreflightTransaction == null && executeScriptOnTargetServer && this.Option.UseTransaction
                    ? await dbConnection.BeginTransactionAsync(cancellationToken)
                    : null;
                var targetTransaction = postgresPreflightTransaction ?? lateTargetTransaction;
                this.transaction = targetTransaction;
                guaranteesTransactionalTarget = targetTransaction != null &&
                    targetDbType is DatabaseType.Postgres or DatabaseType.Sqlite;
                try
                {

                #region Schema sync             

                    if (scriptBuilder != null && executeScriptOnTargetServer)
                    {
                        List<Script> scripts = scriptBuilder.Scripts;

                        if (scripts.Count == 0 && schemaModeOnly && !createSchemas)
                        {
                            this.Feedback(targetDbInterpreter, $"The script to create schema is empty.", FeedbackInfoType.Info);

                            this.isBusy = false;

                            result.InfoType = DbConvertResultInfoType.Information;
                            result.Message = "No any script to execute.";

                            return result;
                        }

                        targetDbInterpreter.Feedback(FeedbackInfoType.Info, "Begin to sync schema...");

                        try
                        {
                            foreach (var schemaName in schemasToCreate)
                            {
                                string createSchemaScript = targetDbScriptGenerator.CreateSchema(new DatabaseSchema { Name = schemaName }).Content;
                                MarkTargetWriteAttempt();
                                var schemaResult = await targetDbInterpreter.ExecuteNonQueryAsync(dbConnection, GetCommandInfo(createSchemaScript, cancellationToken, null, targetTransaction));
                                if (schemaResult.HasError)
                                {
                                    RecordRollback(schemaResult.TransactionRollbacked);
                                    throw new InvalidOperationException(schemaResult.Message);
                                }
                            }

                            if (!this.Option.SplitScriptsToExecute && scripts.Count > 0)
                            {
                                script = scriptBuilder.ToString();
                                targetDbInterpreter.Feedback(FeedbackInfoType.Info, script);

                                MarkTargetWriteAttempt();
                                var executeResult = await targetDbInterpreter.ExecuteNonQueryAsync(dbConnection, GetCommandInfo(script, cancellationToken, null, this.transaction));
                                if (executeResult.HasError)
                                {
                                    RecordRollback(executeResult.TransactionRollbacked);
                                    throw new InvalidOperationException(executeResult.Message);
                                }
                            }
                            else
                            {
                                Func<Script, bool> isValidScript = (s) =>
                                {
                                    return !(s is NewLineScript || s is SpliterScript || string.IsNullOrEmpty(s.Content) || s.Content == targetDbInterpreter.ScriptsDelimiter);
                                };

                                int count = scripts.Where(item => isValidScript(item)).Count();
                                int i = 0;

                                foreach (Script s in scripts)
                                {
                                    if (cancellationToken.IsCancellationRequested)
                                    {
                                        this.Rollback();

                                        break;
                                    }

                                    currentScript = s;

                                    bool isView = s.ObjectType == nameof(View);
                                    bool isRoutineScript = this.IsRoutineScript(s);
                                    bool isRoutineScriptOrView = isRoutineScript || isView;

                                    if (!isValidScript(s))
                                    {
                                        continue;
                                    }

                                    string sql = s.Content?.Trim();

                                    if (!string.IsNullOrEmpty(sql) && sql != targetDbInterpreter.ScriptsDelimiter)
                                    {
                                        i++;

                                        if (!isRoutineScript && targetDbInterpreter.ScriptsDelimiter.Length == 1 && sql.EndsWith(targetDbInterpreter.ScriptsDelimiter))
                                        {
                                            sql = sql.TrimEnd(targetDbInterpreter.ScriptsDelimiter.ToArray());
                                        }

                                        if (!this.hasError)
                                        {
                                            targetDbInterpreter.Feedback(FeedbackInfoType.Info, $"({i}/{count}), executing:{Environment.NewLine} {sql}");

                                            CommandInfo commandInfo = GetCommandInfo(sql, cancellationToken, null, transaction);

                                            commandInfo.ContinueWhenErrorOccurs = isRoutineScriptOrView &&
                                                this.Option.ContinueWhenErrorOccurs && targetTransaction == null;

                                            MarkTargetWriteAttempt();
                                            ExecuteResult executeResult = await targetDbInterpreter.ExecuteNonQueryAsync(dbConnection, commandInfo);

                                            if (executeResult.HasError)
                                            {
                                                RecordRollback(executeResult.TransactionRollbacked);
                                                this.FeedbackFailure(failureContext, failureContext.FindSource(s.DbObject));
                                                if (commandInfo.ContinueWhenErrorOccurs && !executeResult.TransactionRollbacked)
                                                {
                                                    continuedWhenErrorOccured = true;
                                                    continue;
                                                }

                                                this.hasError = true;
                                                result.Message = executeResult.Message;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            if (ex is not OperationCanceledException)
                                this.FeedbackFailure(failureContext, failureContext.FindSource(currentScript?.DbObject));
                            this.Rollback(ex);

                            ConnectionInfo sourceConnectionInfo = sourceDbInterpreter.ConnectionInfo;
                            ConnectionInfo targetConnectionInfo = targetDbInterpreter.ConnectionInfo;

                            SchemaTransferException schemaTransferException = new SchemaTransferException(ex)
                            {
                                SourceServer = sourceConnectionInfo.Server,
                                SourceDatabase = sourceConnectionInfo.Database,
                                TargetServer = targetConnectionInfo.Server,
                                TargetDatabase = targetConnectionInfo.Database
                            };

                            var res = this.HandleError(schemaTransferException);

                            result.InfoType = res.InfoType;
                            result.Message = res.Message;

                            if (ex is DbCommandException dce)
                            {
                                result.ExceptionType = dce.BaseException?.GetType();
                            }
                            else
                            {
                                result.ExceptionType = ex.GetType();
                            }
                        }

                        targetDbInterpreter.Feedback(FeedbackInfoType.Info, "End sync schema.");
                    }

                #endregion

                #region Data sync

                    if (!schemaModeOnly)
                    {
                        await this.SyncData(sourceDbInterpreter, targetDbInterpreter, dbConnection, sourceSchemaInfo, targetSchemaInfo, targetDbScriptGenerator, failureContext, result, cancellationToken, sourceGuard?.Transaction);
                    }

                #endregion

                    cancellationToken.ThrowIfCancellationRequested();
                    if (targetTransaction != null)
                    {
                        if (this.hasError)
                        {
                            this.Rollback();
                            result.Message = string.IsNullOrWhiteSpace(result.Message)
                                ? "Conversion failed. The target transaction was not committed."
                                : $"{result.Message}{Environment.NewLine}The target transaction was not committed.";
                        }
                        else
                        {
                            commitAttempted = true;
                            await targetTransaction.CommitAsync(cancellationToken);
                        }
                    }

                    if (!this.hasError && !continuedWhenErrorOccured && TargetOutcome == TargetWriteOutcome.Uncertain)
                        TargetOutcome = TargetWriteOutcome.Completed;
                }
                catch
                {
                    // A failed commit can mean the server committed before the connection
                    // dropped. Never infer rollback or auto-retry after that point.
                    if (!commitAttempted) this.Rollback();
                    throw;
                }

                this.isBusy = false;
            }

            if (dataErrorProfile != null && !this.hasError && !cancellationToken.IsCancellationRequested)
            {
                DataTransferErrorProfileManager.Remove(dataErrorProfile);
            }

            if (this.hasError)
            {
                result.InfoType = DbConvertResultInfoType.Error;

                if (string.IsNullOrEmpty(result.Message))
                {
                    result.Message = "Convert failed.";
                }
            }
            else if (continuedWhenErrorOccured)
            {
                result.InfoType = DbConvertResultInfoType.Warnning;
                result.Message = "Conversion ran with errors. Review the log for objects that were not migrated.";
            }
            else
            {
                result.InfoType = DbConvertResultInfoType.Information;

                if (this.Option.ExecuteScriptOnTargetServer
                    || this.Target.DbInterpreter.Option.ScriptOutputMode.HasFlag(GenerateScriptOutputMode.WriteToFile)
                   )
                {
                    result.Message = "Convert has finished.";
                }
                else
                {
                    result.Message = "No action was taken.";
                }
            }

            return result;
        }

        private void FeedbackFailure(ConversionFailureContext context, DatabaseObject source)
        {
            var diagnostic = context.Format(source);
            if (diagnostic == null)
                return;

            // No normalization or global logging: preserve multiline source DDL as recorded.
            var info = new FeedbackInfo { InfoType = FeedbackInfoType.Error, IgnoreError = true, Message = diagnostic, Owner = this };
            this.observer?.OnNext(info);
            this.OnFeedback?.Invoke(info);
        }

        private DbConvertResult ColumnMappingError(DbConvertResult result, string message)
        {
            result.InfoType = DbConvertResultInfoType.Error;
            result.Message = message;
            this.isBusy = false;
            this.hasError = true;
            return result;
        }

        private async Task SyncData(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, DbConnection dbConnection, SchemaInfo sourceSchemaInfo, SchemaInfo targetSchemaInfo, DbScriptGenerator targetDbScriptGenerator, ConversionFailureContext failureContext, DbConvertResult result, CancellationToken cancellationToken, DbTransaction guardedSourceSnapshot)
        {
            bool schemaModeOnly = this.Option.GenerateScriptMode == GenerateScriptMode.Schema;
            bool executeScriptOnTargetServer = this.Option.ExecuteScriptOnTargetServer;

            if (!this.hasError && !schemaModeOnly && sourceSchemaInfo.Tables.Count > 0)
            {
                DbInterpreter.DataReadHandler readHandler = null;
                if (executeScriptOnTargetServer || targetDbInterpreter.Option.ScriptOutputMode.HasFlag(GenerateScriptOutputMode.WriteToFile))
                {
                    Dictionary<Table, long> dictTableDataTransferredCount = new Dictionary<Table, long>();

                    readHandler = async (TableDataReadInfo tableDataReadInfo) =>
                    {
                        if (!this.hasError)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                this.Rollback();
                                return;
                            }

                            Table table = tableDataReadInfo.Table;
                            List<TableColumn> columns = tableDataReadInfo.Columns;

                            try
                            {
                                string targetTableSchema = SchemaInfoHelper.GetMappedSchema(table.Schema, this.Option.SchemaMappings) ?? table.Schema;

                                (Table Table, List<TableColumn> Columns) targetTableAndColumns = this.GetTargetTableColumns(targetSchemaInfo, targetTableSchema, table, columns);

                                if (targetTableAndColumns.Table == null || targetTableAndColumns.Columns == null)
                                {
                                    return;
                                }

                                if (executeScriptOnTargetServer)
                                {
                                    DataTable dataTable = tableDataReadInfo.DataTable;

                                    MarkTargetWriteAttempt();
                                    await CopyData(sourceDbInterpreter, targetDbInterpreter, dbConnection, targetDbScriptGenerator, table, columns, targetTableAndColumns.Table, targetTableAndColumns.Columns,
                                        dataTable, this.Option.BulkCopy, cancellationToken, this.Option.SchemaMappings, this.Source.TableNameMappings, this.transaction);

                                    if (!dictTableDataTransferredCount.ContainsKey(table))
                                    {
                                        dictTableDataTransferredCount.Add(table, dataTable.Rows.Count);
                                    }
                                    else
                                    {
                                        dictTableDataTransferredCount[table] += dataTable.Rows.Count;
                                    }

                                    long transferredCount = dictTableDataTransferredCount[table];

                                    double percent = (transferredCount * 1.0 / tableDataReadInfo.TotalCount) * 100;

                                    string strPercent = (percent == (int)percent) ? (percent + "%") : (percent / 100).ToString("P2");

                                    string targetTableName = targetDbInterpreter.GetQuotedDbObjectNameWithSchema(targetTableAndColumns.Table);
                                    targetDbInterpreter.FeedbackProgress($"{(string.Format(this.TableDataSyncProgressMessagePrefixFormat, table.Name))}Transferred {transferredCount}/{tableDataReadInfo.TotalCount} to {targetTableName}, {strPercent}.", table.Name);
                                }
                                else
                                {
                                    var writable = GetWritableColumns(sourceDbInterpreter, columns, targetTableAndColumns.Table,
                                        targetTableAndColumns.Columns, tableDataReadInfo.DataTable);
                                    List<Dictionary<string, object>> data = sourceDbInterpreter.ConvertDataTableToDictionaryList(tableDataReadInfo.DataTable, columns);
                                    GenerateScripts(targetDbScriptGenerator, targetTableAndColumns.Table, writable, data);
                                }
                            }
                            catch (Exception ex)
                            {
                                if (ex is not OperationCanceledException)
                                    this.FeedbackFailure(failureContext, failureContext.FindOriginal(table));
                                this.Rollback(ex);

                                ConnectionInfo sourceConnectionInfo = sourceDbInterpreter.ConnectionInfo;
                                ConnectionInfo targetConnectionInfo = targetDbInterpreter.ConnectionInfo;

                                string mappedTableName = GetMappedTableName(table.Name, this.Source.TableNameMappings);

                                DataTransferException dataTransferException = new DataTransferException(ex)
                                {
                                    SourceServer = sourceConnectionInfo.Server,
                                    SourceDatabase = sourceConnectionInfo.Database,
                                    SourceObject = table.Name,
                                    TargetServer = targetConnectionInfo.Server,
                                    TargetDatabase = targetConnectionInfo.Database,
                                    TargetObject = mappedTableName
                                };

                                if (!this.Option.UseTransaction)
                                {
                                    DataTransferErrorProfileManager.Save(new DataTransferErrorProfile
                                    {
                                        SourceServer = sourceConnectionInfo.Server,
                                        SourceDatabase = sourceConnectionInfo.Database,
                                        SourceTableName = table.Name,
                                        TargetServer = targetConnectionInfo.Server,
                                        TargetDatabase = targetConnectionInfo.Database,
                                        TargetTableName = mappedTableName
                                    });
                                }

                                var res = this.HandleError(dataTransferException);

                                result.InfoType = DbConvertResultInfoType.Error;
                                result.Message = res.Message;
                            }
                        }
                    };
                }

                DbScriptGenerator sourceDbScriptGenerator = DbScriptGeneratorHelper.GetDbScriptGenerator(sourceDbInterpreter);

                if (readHandler != null) sourceDbInterpreter.OnDataRead += readHandler;
                try { await sourceDbScriptGenerator.GenerateDataScriptsAsync(sourceSchemaInfo, cancellationToken, streamForMigration: readHandler != null, postgresSourceSnapshot: guardedSourceSnapshot); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var table = sourceDbScriptGenerator.CurrentTable;
                    if (table != null)
                        this.FeedbackFailure(failureContext, failureContext.FindOriginal(table));
                    throw;
                }
                finally { if (readHandler != null) sourceDbInterpreter.OnDataRead -= readHandler; }

            }
        }

        public static async Task CopyData(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, DbConnection dbConnection, DbScriptGenerator dbScriptGenerator, Table sourceTable, List<TableColumn> sourceTableColumns,
            Table targetTable, List<TableColumn> targetTableColumns, DataTable dataTable, bool useBulkCopy, CancellationToken cancellationToken,
            List<SchemaMappingInfo> schemaMappings = null, Dictionary<string, string> tableNameMappings = null, DbTransaction transaction = null)
        {
            if (dataTable.Rows.Count == 0) return;
            DatabaseType targetDbType = targetDbInterpreter.DatabaseType;
            var writable = GetWritableColumns(sourceDbInterpreter, sourceTableColumns, targetTable, targetTableColumns, dataTable);
            List<Dictionary<string, object>> data = sourceDbInterpreter.ConvertDataTableToDictionaryList(dataTable, sourceTableColumns);

            // Cross-engine SQLite transfers still need the script generator's value conversions.
            if (useBulkCopy && targetDbInterpreter.SupportBulkCopy &&
                (targetDbType != DatabaseType.Sqlite || sourceDbInterpreter.DatabaseType == DatabaseType.Sqlite))
            {
                BulkCopyInfo bulkCopyInfo = GetBulkCopyInfo(sourceDbInterpreter, targetDbInterpreter, targetTable, writable, cancellationToken, transaction);

                if (targetDbType == DatabaseType.Oracle)
                {
                    if (sourceTableColumns.Any(item => item.DataType.ToLower().Contains("datetime2") || item.DataType.ToLower().Contains("timestamp")))
                    {
                        bulkCopyInfo.DetectDateTimeTypeByValues = true;
                    }
                }

                var names = writable.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                if (dataTable.Columns.Cast<DataColumn>().Any(column => !names.Contains(column.ColumnName)))
                {
                    // Provider adapters use the DataTable column names for native bulk mappings.
                    // Never pass synthetic row numbers, generated columns or unplanned values.
                    dataTable = dataTable.Copy();
                    foreach (var name in dataTable.Columns.Cast<DataColumn>().Select(c => c.ColumnName).Where(n => !names.Contains(n)).ToArray())
                        dataTable.Columns.Remove(name);
                }
                await targetDbInterpreter.BulkCopyAsync(dbConnection, dataTable, bulkCopyInfo);
            }
            else
            {
                await InsertData(targetDbInterpreter, dbConnection, dbScriptGenerator, targetTable, writable, data, cancellationToken, transaction);
            }
        }

        private static List<TableColumn> GetWritableColumns(DbInterpreter source, List<TableColumn> sourceColumns,
            Table target, List<TableColumn> targetColumns, DataTable data)
        {
            var selected = data.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToHashSet(StringComparer.Ordinal);
            var omitted = sourceColumns.Where(c => (source.Option.ExcludeIdentityForData && c.IsIdentity)
                || (source.Option.ExcludeGeometryForData && DataTypeHelper.IsGeometryType(c.DataType)))
                .Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var writable = targetColumns.Where(c => !MigrationColumnMap.IsGenerated(c) && !omitted.Contains(c.Name)).ToList();
            foreach (var column in writable)
                if (!selected.Contains(column.Name))
                    throw new NotSupportedException($"No source value was read for {target.Schema}.{target.Name}.{column.Name}.");
            if (data.Rows.Count != 0 && writable.Count == 0)
                throw new NotSupportedException($"No writable mapped columns for {target.Schema}.{target.Name}.");
            return writable;
        }

        public static async Task InsertData(DbInterpreter targetDbInterpreter, DbConnection dbConnection, DbScriptGenerator dbScriptGenerator,
                                            Table targetTable, List<TableColumn> targetTableColumns, List<Dictionary<string, object>> data, 
                                            CancellationToken cancellationToken, DbTransaction transaction = null)
        {
            if (data.Count == 0)
                return;

            (Dictionary<string, object> Parameters, string Script) scriptResult = GenerateScripts(dbScriptGenerator, targetTable, targetTableColumns, data);

            string script = scriptResult.Script;
            if (string.IsNullOrWhiteSpace(script))
                throw new InvalidOperationException($"No INSERT statement was generated for {targetTable.Name}.");

            async Task ExecuteInsert(string sql)
            {
                var executeResult = await targetDbInterpreter.ExecuteNonQueryAsync(dbConnection, GetCommandInfo(sql, cancellationToken, scriptResult.Parameters, transaction));
                if (executeResult.HasError)
                    throw new InvalidOperationException(executeResult.Message);
            }

            string delimiter = ");" + Environment.NewLine;

            if (!script.Contains(delimiter))
            {
                await ExecuteInsert(script);
            }
            else
            {
                var items = script.Split(delimiter);

                List<string> insertItems = new List<string>();

                foreach (var item in items)
                {
                    if (item.Trim().ToUpper().StartsWith("INSERT INTO "))
                    {
                        insertItems.Add(item);
                    }
                    else
                    {
                        if (insertItems.Any())
                        {
                            insertItems[insertItems.Count - 1] += (delimiter + item);
                        }
                    }
                }

                int count = 0;

                foreach (var item in insertItems)
                {
                    count++;

                    var cmd = count < insertItems.Count ? (item + delimiter).Trim().Trim(';') : item;

                    await ExecuteInsert(cmd);
                }
            }
        }

        private bool IsRoutineScript(Script script)
        {
            return script.ObjectType == nameof(Function) || script.ObjectType == nameof(Procedure) || script.ObjectType == nameof(TableTrigger);
        }

        public static (Dictionary<string, object> Parameters, string Script) GenerateScripts(DbScriptGenerator targetDbScriptGenerator, Table table, List<TableColumn> columns, List<Dictionary<string, object>> data)
        {
            StringBuilder sb = new StringBuilder();

            Dictionary<string, object> parameters = targetDbScriptGenerator.AppendDataScripts(sb, table, columns, new Dictionary<long, List<Dictionary<string, object>>>() { { 1, data } });

            string script = sb.ToString().Trim().Trim(';');

            return (parameters, script);
        }

        #region Not use it currently, because bulkcopy doesn't care identity and insert script has excluded the identity columns.
        private async Task SetIdentityEnabled(IEnumerable<TableColumn> identityTableColumns, DbInterpreter dbInterpreter, DbScriptGenerator scriptGenerator,
                                             DbConnection dbConnection, DbTransaction transaction, bool enabled, CancellationToken cancellationToken)
        {
            foreach (var item in identityTableColumns)
            {
                string sql = scriptGenerator.SetIdentityEnabled(item, enabled).Content;

                if (!string.IsNullOrEmpty(sql))
                {
                    CommandInfo commandInfo = GetCommandInfo(sql, cancellationToken, null, transaction);
                    commandInfo.ContinueWhenErrorOccurs = true;

                    await dbInterpreter.ExecuteNonQueryAsync(dbConnection, commandInfo);
                }
            }
        }
        #endregion

        private void MarkTargetWriteAttempt()
        {
            TargetOutcome = TargetWriteOutcome.Uncertain;
        }

        private void RecordRollback(bool confirmed)
        {
            if (confirmed && guaranteesTransactionalTarget && !commitAttempted && TargetOutcome == TargetWriteOutcome.Uncertain)
                TargetOutcome = TargetWriteOutcome.RolledBack;
        }

        private void Rollback(Exception ex = null)
        {
            if (ex is DbCommandException { HasRollbackedTransaction: true })
            {
                RecordRollback(true);
                return;
            }
            if (commitAttempted || this.transaction?.Connection?.State != ConnectionState.Open)
                return;
            try
            {
                this.transaction.Rollback();
                RecordRollback(true);
            }
            catch (Exception)
            {
                // Without an acknowledged rollback, report the outcome as uncertain.
            }
        }

        private static CommandInfo GetCommandInfo(string commandText, CancellationToken cancellationToken, Dictionary<string, object> parameters = null, DbTransaction transaction = null)
        {
            CommandInfo commandInfo = new CommandInfo()
            {
                CommandType = CommandType.Text,
                CommandText = commandText,
                Parameters = parameters,
                Transaction = transaction,
                CancellationToken = cancellationToken
            };

            return commandInfo;
        }

        private static BulkCopyInfo GetBulkCopyInfo(DbInterpreter sourceDbInterpreter, DbInterpreter targetDbInterpreter, Table targetTable, List<TableColumn> tableColumns, CancellationToken cancellationToken, DbTransaction transaction)
        {
            return new BulkCopyInfo
            {
                SourceDatabaseType = sourceDbInterpreter.DatabaseType,
                DestinationTableName = targetTable.Name,
                DestinationTableSchema = targetTable.Schema ?? targetDbInterpreter.DefaultSchema,
                Columns = tableColumns,
                Transaction = transaction,
                CancellationToken = cancellationToken
            };
        }

        private static string GetMappedTableName(string tableName, Dictionary<string, string> tableNameMappings = null)
            => SchemaInfoHelper.GetMappedTableName(tableName, tableNameMappings);

        public static async Task<(List<string> SourceSchemas, List<string> TargetSchemas)> GetSourceAndTargetSchemas(DatabaseType sourceDbType, DatabaseType targetDbType, ConnectionInfo sourceDbConnectionInfo, ConnectionInfo targetDbConnectionInfo)
        {
            DbInterpreterOption option = new DbInterpreterOption() { };

            DbInterpreter sourceInterpreter = DbInterpreterHelper.GetDbInterpreter(sourceDbType, sourceDbConnectionInfo, option);
            DbInterpreter targetInterpreter = DbInterpreterHelper.GetDbInterpreter(targetDbType, targetDbConnectionInfo, option);

            List<string> sourceSchemas = new List<string>();
            List<string> targetSchemas = new List<string>();

            try
            {
                sourceSchemas = (await sourceInterpreter.GetDatabaseSchemasAsync()).Select(item => item.Name).ToList();
                targetSchemas = (await targetInterpreter.GetDatabaseSchemasAsync()).Select(item => item.Name).ToList();
            }
            catch (Exception)
            {
            }

            return (sourceSchemas, targetSchemas);
        }

        public static List<SchemaMappingInfo> GetAutoMappedSchemas(List<string> sourceSchemas, List<string> targetSchemas)
        {
            List<SchemaMappingInfo> schemaMappingInfos = new List<SchemaMappingInfo>();

            if (sourceSchemas != null && targetSchemas != null)
            {
                foreach (string sourceSchema in sourceSchemas)
                {
                    string targetSchema = targetSchemas.FirstOrDefault(item => item.ToUpper() == sourceSchema.ToUpper());

                    if (targetSchema != null)
                    {
                        schemaMappingInfos.Add(new SchemaMappingInfo() { SourceSchema = sourceSchema, TargetSchema = targetSchema });
                    }
                }
            }

            return schemaMappingInfos;
        }

        private DbConvertResult HandleError(ConvertException ex)
        {
            this.hasError = true;
            this.isBusy = false;

            string errMsg = ExceptionHelper.GetExceptionDetails(ex);
            this.Feedback(this, errMsg, FeedbackInfoType.Error);

            DbConvertResult result = new DbConvertResult();
            result.InfoType = DbConvertResultInfoType.Error;
            result.Message = errMsg;

            return result;
        }

        private (Table Table, List<TableColumn> Columns) GetTargetTableColumns(SchemaInfo targetSchemaInfo, string targetSchema, Table sourceTable, List<TableColumn> sourceColumns)
        {
            string mappedTableName = GetMappedTableName(sourceTable.Name, this.Source.TableNameMappings);

            var engine = this.Target.DbInterpreter.DatabaseType;
            var key = MigrationColumnMap.TableKey(engine, targetSchema, mappedTableName);
            Table targetTable = targetSchemaInfo.Tables.SingleOrDefault(item => MigrationColumnMap.TableKey(engine, item.Schema, item.Name) == key)
                ?? throw new NotSupportedException($"Target table {key.Schema}.{key.Name} is missing from the conversion plan.");
            var columns = MigrationColumnMap.ColumnsFor(targetSchemaInfo, engine, targetTable);
            var pairs = MigrationColumnMap.Pair(sourceColumns, columns, $"{targetTable.Schema}.{targetTable.Name}");
            return (targetTable, pairs.Select(pair => pair.Target).ToList());
        }

        public void Feedback(object owner, string content, FeedbackInfoType infoType = FeedbackInfoType.Info, bool enableLog = true)
        {
            if (infoType == FeedbackInfoType.Error)
            {
                this.hasError = true;
            }

            FeedbackInfo info = new FeedbackInfo() { InfoType = infoType, Message = StringHelper.ToSingleEmptyLine(content), Owner = owner };

            FeedbackHelper.Feedback(this.observer, info, enableLog);

            if (this.OnFeedback != null)
            {
                this.OnFeedback(info);
            }
        }

        public void Dispose()
        {
            this.Source = null;
            this.Target = null;
            this.transaction = null;
        }
    }
}

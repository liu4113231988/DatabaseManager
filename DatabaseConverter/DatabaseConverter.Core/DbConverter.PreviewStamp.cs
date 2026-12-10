using DatabaseInterpreter.Core;
using DatabaseInterpreter.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DatabaseConverter.Core;

public partial class DbConverter
{
    private string GetMigrationPreviewStamp(DbInterpreter source, DbInterpreter target, string sourceShape,
        List<UserDefinedType> userDefinedTypes, List<SchemaMappingInfo> mappings)
    {
        var stamp = new StringBuilder();
        void Add(string value)
        {
            value ??= string.Empty;
            stamp.Append(value.Length).Append(':').Append(value);
        }

        void AddEndpoint(DbInterpreter interpreter)
        {
            var connection = interpreter.ConnectionInfo;
            Add(interpreter.DatabaseType.ToString());
            Add(connection?.Server);
            Add(connection?.Port);
            Add(connection?.Database);
            Add(connection?.UserId);
            Add(connection?.IntegratedSecurity == true ? "integrated" : "");
            Add(connection?.IsDba == true ? "dba" : "");
            Add(connection?.UseSsl == true ? "ssl" : "");
            // Do not include secrets or mutable session state (e.g. ServerVersion).
        }
        AddEndpoint(source);
        AddEndpoint(target);
        Add(sourceShape);
        if (userDefinedTypes?.Count > 0)
            Add(SchemaInfoHelper.GetMigrationShapeStamp(new SchemaInfo { UserDefinedTypes = userDefinedTypes }));
        Add(this.Option.NcharToDoubleChar ? "nchar-double" : "nchar-accepted");
        Add(this.Option.CreateSchemaIfNotExists ? "create-schemas" : "existing-schemas");
        foreach (var mapping in mappings.OrderBy(m => m.SourceSchema, StringComparer.Ordinal).ThenBy(m => m.TargetSchema, StringComparer.Ordinal))
        {
            Add(mapping.SourceSchema);
            Add(mapping.TargetSchema);
        }

        // Endpoint settings are compared without retaining or publishing contents.
        return System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
    }
}

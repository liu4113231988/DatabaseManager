using DatabaseInterpreter.Model;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DatabaseConverter.Core
{
    public partial class DbConverter
    {
        // Only inspect the header of a catalog DDL statement. In particular, never
        // replace keywords in a view's string literals or in a routine/trigger body.
        // Exclude MySQL's executable comments from the ordinary comment grammar.
        private const string DdlTrivia = @"(?:\s|--[^\r\n]*(?:\r?\n|\r|\z)|/\*(?!\!|M\!)[\s\S]*?\*/)*";
        private const RegexOptions DdlOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly TimeSpan DdlMatchTimeout = TimeSpan.FromSeconds(1);
        private static readonly Regex AlterHeader = new Regex(
            @"\A" + DdlTrivia + @"(?<verb>ALTER)\b" + DdlTrivia +
            @"(?:VIEW|FUNCTION|PROCEDURE|PROC|TRIGGER)\b", DdlOptions, DdlMatchTimeout);
        private static readonly Regex ReplaceHeader = new Regex(
            @"\A" + DdlTrivia + @"CREATE\b" + DdlTrivia + @"(?<modifier>OR\b" + DdlTrivia +
            @"(?:REPLACE|ALTER)\b)", DdlOptions, DdlMatchTimeout);
        private static readonly Regex IfNotExistsHeader = new Regex(
            @"\A" + DdlTrivia + @"CREATE\b" + DdlTrivia +
            @"(?:VIEW|FUNCTION|PROCEDURE|PROC|TRIGGER)\b" + DdlTrivia +
            @"(?<modifier>IF\b" + DdlTrivia + @"NOT\b" + DdlTrivia + @"EXISTS\b)", DdlOptions, DdlMatchTimeout);
        private static readonly Regex CreateHeader = new Regex(
            @"\A" + DdlTrivia + @"CREATE\b", DdlOptions, DdlMatchTimeout);
        private static readonly Regex UnsafeHeaderTail = new Regex(
            @"\A" + DdlTrivia + @"CREATE\b" + DdlTrivia +
            @"(?:OR\b|/\*(?:!|M!))", DdlOptions, DdlMatchTimeout);

        private static IEnumerable<ScriptDbObject> ScriptObjects(SchemaInfo schema) =>
            schema.Views.Cast<ScriptDbObject>().Concat(schema.Functions).Concat(schema.Procedures).Concat(schema.TableTriggers);

        // Migration creates objects; object replacement belongs in an explicit
        // schema synchronization workflow. A catalog preflight alone cannot prevent
        // replacement if a second session creates a conflicting object afterwards.
        public static void MakeMigrationScriptsCreateOnly(SchemaInfo schema)
        {
            foreach (var item in ScriptObjects(schema))
                MakeMigrationScriptCreateOnly(item);
        }

        private static void MakeMigrationScriptCreateOnly(ScriptDbObject item)
        {
            string definition = item.Definition;
            if (!string.IsNullOrWhiteSpace(definition))
            {
                // SQL Server stores the most recent module DDL, which may begin with ALTER.
                var alter = AlterHeader.Match(definition).Groups["verb"];
                if (alter.Success)
                    definition = definition.Remove(alter.Index, alter.Length).Insert(alter.Index, "CREATE");
            }
            if (string.IsNullOrWhiteSpace(definition) || !CreateHeader.IsMatch(definition))
                throw new NotSupportedException($"Cannot safely create {item.Schema}.{item.Name}: its definition must start with CREATE.");
            var replace = ReplaceHeader.Match(definition).Groups["modifier"];
            if (replace.Success)
                definition = definition.Remove(replace.Index, replace.Length).Insert(replace.Index, " ");
            var idempotent = IfNotExistsHeader.Match(definition).Groups["modifier"];
            if (idempotent.Success)
                definition = definition.Remove(idempotent.Index, idempotent.Length).Insert(idempotent.Index, " ");
            if (UnsafeHeaderTail.IsMatch(definition))
                throw new NotSupportedException($"Cannot safely create {item.Schema}.{item.Name}: unsupported CREATE modifier.");
            item.Definition = definition;
        }
    }
}

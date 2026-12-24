using DatabaseInterpreter.Model;

namespace DatabaseManager.AppCore.Common;

/// <summary>Resolve a bounded projected shape using catalog columns only.
/// The caller supplies already-loaded metadata or initiates an asynchronous read.
/// Null means the shape is not yet safe to expand; no editor SQL is executed.</summary>
public static class SqlCompletionProjection
{
    public static StringComparer NameComparer(DatabaseType type) =>
        type is DatabaseType.Postgres or DatabaseType.KingbaseES or DatabaseType.Oracle or DatabaseType.DM
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static IReadOnlyList<string>? ResolveColumns(SqlCompletionTable reference,
        Func<SqlCompletionTable,IReadOnlyList<string>?> physicalColumns, DatabaseType type,
        bool includeAmbiguous = false)
    {
        // Plain physical tables need no logical expansion or duplicate output
        // filtering; preserve the normal hot-path cache and allocation cost.
        if(reference.Name.Length>0&&reference.WildcardSource is null&&reference.ProjectionParts is null&&reference.OutputColumns is null)
            return physicalColumns(reference);
        int budget=256;
        var comparer=NameComparer(type);
        IReadOnlyList<string>? raw=Resolve(reference,0,includeAmbiguous);
        if(raw is null||includeAmbiguous)return raw;
        // Do not collapse repeated output names into apparently unique fields;
        // providers differ in whether duplicate derived names are legal/renamed.
        var counts=new Dictionary<string,int>(comparer);
        foreach(var name in raw)counts[name]=counts.GetValueOrDefault(name)+1;
        return raw.Where(name=>counts[name]==1).ToArray();

        IReadOnlyList<string>? Resolve(SqlCompletionTable table,int nesting,bool requireComplete)
        {
            if(nesting>16||--budget<0)return null;
            if(table.WildcardSource is { } source)return Resolve(source,nesting+1,true);
            if(table.ProjectionParts is { } parts)
            {
                if(requireComplete&&!table.CompleteOutput||parts.Count>16384)return null;
                var result=new List<string>();
                bool unavailable=false;
                foreach(var part in parts)
                {
                    if(part.Name is { } declared)
                    {
                        result.Add(SqlCompletion.NormalizeIdentifier(declared,type));
                        continue;
                    }
                    if(part.Sources is not { Count:>0 } sources){unavailable=true;continue;}
                    // Request all missing sources in one pass; do not serialize
                    // asynchronous catalog loading behind the first miss.
                    var fields=sources.Select(t=>Resolve(t,nesting+1,true)).ToArray();
                    if(fields.Any(c=>c is null)){unavailable=true;continue;}
                    if(part.UsingNames is { } usingNames)
                    {
                        if(fields.Length!=2||usingNames.Count==0){unavailable=true;continue;}
                        var left=fields[0]!;var right=fields[1]!;
                        var keys=usingNames.Select(n=>SqlCompletion.NormalizeIdentifier(n,type)).ToArray();
                        var keySet=new HashSet<string>(keys,comparer);
                        if(keySet.Count!=keys.Length||keys.Any(k=>left.Count(n=>comparer.Equals(n,k))!=1||right.Count(n=>comparer.Equals(n,k))!=1))
                        {unavailable=true;continue;}
                        if(type is DatabaseType.Postgres or DatabaseType.KingbaseES)
                        {
                            result.AddRange(keys.Select(k=>left.Single(n=>comparer.Equals(n,k))));
                            result.AddRange(left.Where(n=>!keySet.Contains(n)));
                        }
                        else if(type==DatabaseType.Sqlite)result.AddRange(left);
                        else {unavailable=true;continue;}
                        result.AddRange(right.Where(n=>!keySet.Contains(n)));
                    }
                    else
                        foreach(var fieldList in fields)result.AddRange(fieldList!);
                    if(result.Count>16384)return null;
                }
                return unavailable?null:result;
            }
            if(table.OutputColumns is { } names)
            {
                if(requireComplete&&!table.CompleteOutput||names.Count==0||names.Count>16384)return null;
                return names.Select(c=>SqlCompletion.NormalizeIdentifier(c,type)).ToArray();
            }
            return table.Name.Length==0?null:physicalColumns(table);
        }
    }
}

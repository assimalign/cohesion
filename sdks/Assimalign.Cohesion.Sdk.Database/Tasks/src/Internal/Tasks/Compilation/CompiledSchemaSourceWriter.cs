using System;

using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Sdk.Database.Tasks.Internal;

/// <summary>Maps Roslyn-lowered declarations onto the SQL schema package's canonical contract.</summary>
internal static class CompiledSchemaSourceWriter
{
    public static SqlCompiledSchema Create(SchemaSourceModel source, string modelName)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!string.Equals(modelName, "Sql", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CompiledModelUnsupported, modelName));
        }

        return source.Declaration.Compile();
    }
}

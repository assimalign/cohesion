using System;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

// Keep the two components separate. A delimited table name can itself contain a dot.
internal readonly record struct SqlTableId(string Schema, string Name)
{
    internal static string Normalize(string schema)
        => string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase) ? "dbo" : schema ?? string.Empty;

    internal string Path => Schema == "dbo" ? $"tables.{Name}" : $"schemas.{Schema}.tables.{Name}";

    public bool Equals(SqlTableId other)
        => StringComparer.OrdinalIgnoreCase.Equals(Schema, other.Schema) &&
            StringComparer.OrdinalIgnoreCase.Equals(Name, other.Name);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Schema), StringComparer.OrdinalIgnoreCase.GetHashCode(Name));
}

using System.Text.Json.Serialization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>Describes a compiled SQL table column.</summary>
/// <param name="Name">The column name.</param>
/// <param name="Type">The storage type, or null for a custom type declared outside the document.</param>
/// <param name="IsNullable">Whether null values are permitted.</param>
/// <param name="MaxLength">The optional maximum length.</param>
/// <param name="Precision">The optional decimal precision.</param>
/// <param name="Scale">The optional decimal scale; a compiled table normalizes an omitted scale to zero when precision is given.</param>
/// <param name="CustomType">
/// The optional domain or enum name.
/// </param>
/// <param name="DefaultLiteral">
/// The rendered typed default or raw <c>DefaultSql</c> literal as written, including SQL quotes
/// for a string, or null when no default is declared. The SQL engine validates and canonicalizes
/// the literal before applying it.
/// </param>
public sealed record CompiledSchemaColumn(
    string Name,
    DatabaseType? Type,
    bool IsNullable,
    int? MaxLength = null,
    int? Precision = null,
    int? Scale = null,
    string? CustomType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DefaultLiteral = null);

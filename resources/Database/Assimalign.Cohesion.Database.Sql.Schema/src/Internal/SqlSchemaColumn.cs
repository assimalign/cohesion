namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal sealed record SqlSchemaColumn(CompiledSchemaColumn Definition, bool HasValue, object? Value);

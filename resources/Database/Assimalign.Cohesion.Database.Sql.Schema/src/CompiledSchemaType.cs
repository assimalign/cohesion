using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Describes a compiled custom scalar type: a domain declared by <c>database.Domain(name)</c>,
/// which the migration add-on creates over the storage type with <c>CREATE DOMAIN</c>.
/// </summary>
/// <param name="Name">The SQL identifier of the domain.</param>
/// <param name="StorageType">The underlying storage type.</param>
/// <param name="Precision">The decimal precision.</param>
/// <param name="Scale">The decimal scale; omitted scale becomes zero with an explicit precision in a compiled schema.</param>
public sealed record CompiledSchemaType(string Name, DatabaseType StorageType, int? Precision, int? Scale);

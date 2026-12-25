using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record EntitySlot
{
    /// <summary>
    /// Gets the entity's own table or its second table.
    /// </summary>
    public required SqlTable Table { get; init; }

    public required string Column { get; init; }

    public partial string Place => $"{Table.Name}.{Column}";
}

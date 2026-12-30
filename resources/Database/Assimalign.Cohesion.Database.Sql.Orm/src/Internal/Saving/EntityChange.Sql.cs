using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityChange
{
    /// <summary>
    /// Gets or sets the change of the row in the entity's own table, if there is one.
    /// </summary>
    public SqlRowChange? MainRow { get; set; }

    /// <summary>
    /// Gets a value of the row as the client sends it.
    /// </summary>
    /// <param name="slot">The index of the value.</param>
    /// <returns>The value.</returns>
    public object? GetSent(int slot) => Row[slot] == EntityEntry.Unknown ? null : Map.Slots[slot].Mapping.Stored.ToSent(Row[slot]);
}

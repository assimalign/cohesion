using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SavePlan
{
    /// <summary>
    /// Gets the statements in the order to send them.
    /// </summary>
    public IReadOnlyList<SqlSaveStatement> Statements => field ??= SqlSaveStatement.Create(SqlRowPlan.Create([.. Changes.Values.Where(change => change.IsChanged)], Pairs));

    // A part goes with the row that it shares, unless it belongs to the entity that gets the row next.
    partial void Complete()
    {
        HashSet<(EntityState, int, EntityKey)> owners = [.. Changes.Values.Where(change => change.State is EntityState.Added or EntityState.Removed && !change.Map.IsPart)
            .Select(change => (change.State, change.Map.Table.Place, change.Key))];
        foreach (EntityChange change in Changes.Values.Where(change => change.Map.IsPart && change.State != EntityState.Removed))
        {
            bool isKept = change.State == EntityState.Added ? owners.Contains((EntityState.Added, change.Map.Table.Place, change.Key))
                : change.References.Values.Any(related => related?.State == EntityState.Added);
            if (!isKept && owners.Contains((EntityState.Removed, change.Map.Table.Place, change.Key)))
            {
                change.State = EntityState.Removed;
            }
        }
    }
}

using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record EntitySlot
{
    public required SqlOrmColumn Column { get; init; }

    public partial string Place => $"{Column.Table.FullName}.{Column.Name}";
}

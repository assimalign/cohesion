using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityLink
{
    /// <summary>
    /// Gets the table between both, or <see langword="null"/> when one of them has a foreign key.
    /// </summary>
    public SqlOrmTable? Join { get; private set; }

    /// <summary>
    /// Gets the columns of the join table for <see cref="SourceSlots"/>.
    /// </summary>
    public IReadOnlyList<string> SourceColumns { get; private set; } = [];

    /// <summary>
    /// Gets the columns of the join table for <see cref="TargetSlots"/>.
    /// </summary>
    public IReadOnlyList<string> TargetColumns { get; private set; } = [];

    public void SetJoin(SqlOrmTable join)
    {
        Join = join;
        SourceColumns = [.. join.ForeignKeys.Where(key => key.Navigation == Navigation.Inverse).Select(key => key.Column.Name)];
        TargetColumns = [.. join.ForeignKeys.Where(key => key.Navigation == Navigation).Select(key => key.Column.Name)];
    }
}

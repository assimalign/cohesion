using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// One identity per targeted binding, including separate aliases of the same table.
/// </summary>
internal sealed record SqlLockRowsPlan(SqlRelationPlan Input, SqlLockingClause Clause,
    IReadOnlyList<(int Binding, SqlCatalogTable Table, string Name)> Targets) : SqlRelationPlan
{
    internal override IReadOnlyList<SqlProjection> OutputProjections => Input.OutputProjections;
    internal override IReadOnlyList<SqlCatalogColumn> OutputColumns => Input.OutputColumns;
    internal override IReadOnlyList<SqlRelationBinding>? OutputBindings => Input.OutputBindings;

    internal string Detail => $"FOR {(Clause.IsUpdate ? "UPDATE" : "SHARE")} OF " +
        string.Join(", ", Targets.Select(target => target.Name)) + " " +
        (Clause.WaitPolicy switch
        {
            SqlLockWaitPolicy.NoWait => "NOWAIT",
            SqlLockWaitPolicy.SkipLocked => "SKIP LOCKED",
            _ => "WAIT",
        });
}

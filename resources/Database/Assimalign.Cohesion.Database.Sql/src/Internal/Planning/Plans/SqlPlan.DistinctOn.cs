using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[DebuggerDisplay("DistinctOn")]
[DebuggerTypeProxy(typeof(SqlDistinctOnPlan.DebugView))]
internal sealed record SqlDistinctOnPlan : SqlRelationPlan
{
    internal SqlDistinctOnPlan(SqlRelationPlan input, IReadOnlyList<SqlProjection> projections,
        IReadOnlyList<int> keySlots, SqlRowCount? limit, SqlRowCount? offset)
    {
        Input = input;
        Projections = projections;
        KeySlots = keySlots;
        Limit = limit;
        Offset = offset;
    }

    internal SqlRelationPlan Input { get; init; }
    internal IReadOnlyList<SqlProjection> Projections { get; }
    internal IReadOnlyList<int> KeySlots { get; }
    internal SqlRowCount? Limit { get; init; }
    internal SqlRowCount? Offset { get; init; }
    internal override IReadOnlyList<SqlProjection> OutputProjections => Projections;
    internal override IReadOnlyList<SqlCatalogColumn> OutputColumns => Input.OutputColumns;
    internal override IReadOnlyList<SqlRelationBinding>? OutputBindings => Input.OutputBindings;

    private sealed class DebugView
    {
        public DebugView(SqlDistinctOnPlan value) { _ = value; }
    }
}

// The leading terms define group equality. Their values travel with the completed
// projection through the existing sort and spill codec, including for unprojected keys.
internal sealed class SqlDistinctOnOrdering : List<SqlBoundOrdering>
{
    internal SqlDistinctOnOrdering(int keyCount) => KeyCount = keyCount;

    internal void CaptureKeys(object?[] output, object?[] keys)
        => System.Array.Copy(keys, 0, output, output.Length - KeyCount, KeyCount);

    internal int KeyCount { get; }
    internal bool HasComputedColumn { get; set; }
}

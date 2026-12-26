using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A correlated equality-prefix seek into one input, with probe ordinals in
/// the accumulated physical row and the inner columns of the seek prefix, resolved
/// once when the statement is planned rather than by name for every outer row.
/// A null path means a buffered nested-loop scan.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlJoinIndexPath")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinIndexPath.DebugView))]
internal record SqlJoinIndexPath(
    int InnerBinding,
    SqlCatalogIndex Index,
    IReadOnlyList<int> OuterOrdinals,
    IReadOnlyList<SqlCatalogColumn> InnerColumns)
{
    internal IReadOnlyList<SqlJoinIndexPath>? Alternatives { get; set; }

    /// <summary>
    /// The index for the two tables in the other order, kept where the first one has a key of an enclosing row.
    /// </summary>
    internal SqlJoinIndexPath? Reverse { get; init; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinIndexPath _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinIndexPath value)
        {
            _target = value;
        }

        public int InnerBinding => _target.InnerBinding;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogIndex Index => _target.Index;
        public global::System.Collections.Generic.IReadOnlyList<int> OuterOrdinals => _target.OuterOrdinals;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogColumn> InnerColumns => _target.InnerColumns;
    }
}

using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A relation's source, qualifier and position in a joined row.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlRelationBinding")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlRelationBinding.DebugView))]
internal sealed record SqlRelationBinding(SqlRelationSource Source, SqlRelationReference Reference, int Offset)
{
    // Physical cells beyond the SQL columns have no entry in the relation namespace.
    internal bool IsTarget { get; init; }
    internal bool IsNullExtended { get; set; }
    internal bool TracksPresence { get; init; }
    internal int FrameWidth => Source.Columns.Count + (IsTarget ? SqlRecordLocation.FrameCells : TracksPresence ? 1 : 0);
    internal int ReadWidth => Source.Reads is { } reads ? reads.Count + FrameWidth - Source.Columns.Count : FrameWidth;
    internal int EstimatedRowBytes => 24 + 8 * FrameWidth + 32 * ReadWidth;
    // The location of a target's record is there, or the mark of a source that is present.
    internal int HiddenOrdinal => Offset + Source.Columns.Count;

    // USING hides only unqualified right columns, never their qualified references.
    internal HashSet<int>? HiddenColumns { get; set; }

    /// <summary>Merged USING expressions keyed by their preserved physical column ordinal.</summary>
    internal Dictionary<int, SqlUsingColumn>? UsingColumns { get; set; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlRelationBinding _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlRelationBinding value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlRelationSource Source => _target.Source;
        public global::Assimalign.Cohesion.Database.Sql.Language.SqlRelationReference Reference => _target.Reference;
        public int Offset => _target.Offset;
    }
}

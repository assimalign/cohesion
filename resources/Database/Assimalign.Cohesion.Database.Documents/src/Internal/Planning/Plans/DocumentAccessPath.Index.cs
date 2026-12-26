using System.Collections.Generic;
using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Documents.Internal;

[global::System.Diagnostics.DebuggerDisplay("DocumentIndexPath")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexPath.DebugView))]
internal sealed record DocumentIndexPath(DocumentIndexMetadata Index, DocumentSeekBound? Lower, DocumentSeekBound? Upper, IReadOnlyList<object>? EqualityPrefix = null) : DocumentAccessPath
{
    internal BTreeRangeCount? Estimate { get; init; }

    // EqualityPrefix leaves the position of this list out.
    internal DocumentIndexList? List { get; init; }

    // The count of some values of a long list stands for all of them.
    internal bool IsSampled { get; init; }

    // The start of a LIKE pattern is all that limits the entries.
    internal bool IsPattern { get; init; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexPath _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexPath value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Documents.Internal.DocumentIndexMetadata Index => _target.Index;
        public global::Assimalign.Cohesion.Database.Documents.Internal.DocumentSeekBound? Lower => _target.Lower;
        public global::Assimalign.Cohesion.Database.Documents.Internal.DocumentSeekBound? Upper => _target.Upper;
        public global::System.Collections.Generic.IReadOnlyList<object>? EqualityPrefix => _target.EqualityPrefix;
    }
}

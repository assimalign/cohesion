using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The unique index in which one validation looks for the parents of a constraint, and the last parents it
// found. The transaction holds those until it ends, so many children of one parent need one look.
[DebuggerDisplay("SqlDeferredParentKeys")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlDeferredParentKeys
{
    private const int limit = 1024;
    private readonly HashSet<IndexKey> _found = [];

    internal SqlDeferredParentKeys(SqlBoundReference reference, SqlLiveIndex index, int[] childOrdinals)
    {
        Reference = reference;
        Index = index;
        ChildOrdinals = childOrdinals;
    }

    internal SqlBoundReference Reference { get; }
    internal SqlLiveIndex Index { get; }

    // The columns of the child in the order of the index.
    internal int[] ChildOrdinals { get; }

    internal bool Contains(IndexKey key) => _found.Contains(key);

    internal void Add(IndexKey key)
    {
        if (_found.Count == limit) { _found.Clear(); }
        _found.Add(key);
    }

    private sealed class DebugView
    {
        public DebugView(SqlDeferredParentKeys value)
        {
            Reference = value.Reference;
            Index = value.Index;
        }

        public SqlBoundReference Reference { get; }
        public SqlLiveIndex Index { get; }
    }
}

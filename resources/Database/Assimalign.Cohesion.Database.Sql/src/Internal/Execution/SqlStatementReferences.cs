using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Shared by copies of the statement context. Definitions are read under object intent locks;
// this state never survives into the next statement, including in an explicit transaction.
[global::System.Diagnostics.DebuggerDisplay("SqlStatementReferences")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementReferences.DebugView))]
internal sealed class SqlStatementReferences
{
    internal long ReferenceCatalogTableVisits;
    internal int IncomingReferenceBuilds;
    internal int ReferenceIntentLockBatches;
    internal int ConstraintLookupBuilds;
    internal int LiveIndexBuilds;

    private Dictionary<ulong, IReadOnlyList<SqlBoundReference>>? _incoming;
    internal Dictionary<ulong, IReadOnlyList<SqlBoundReference>> Incoming => _incoming ??= [];
    private Dictionary<SqlCatalogConstraint, SqlCatalogTable>? _parents;
    internal Dictionary<SqlCatalogConstraint, SqlCatalogTable> Parents => _parents ??= [];
    private Dictionary<SqlCatalogConstraint, SqlBoundReference>? _bindings;
    internal Dictionary<SqlCatalogConstraint, SqlBoundReference> Bindings => _bindings ??= [];
    private Dictionary<SqlBoundConstraintKey, SqlConstraintLookup>? _lookups;
    internal Dictionary<SqlBoundConstraintKey, SqlConstraintLookup> Lookups => _lookups ??= [];

    // A record-page statement keeps just its index dictionary. A numbered
    // write also needs checked versions, shared by every copy of the context.
    // Keep the same dictionary when adding or releasing them.
    private object? _indexState;
    internal Dictionary<SqlCatalogTable, List<SqlLiveIndex>> LiveIndexes
        => _indexState is LockedRows rows ? rows.Indexes :
            (Dictionary<SqlCatalogTable, List<SqlLiveIndex>>)(_indexState ??= new Dictionary<SqlCatalogTable, List<SqlLiveIndex>>());

    internal LockedRows CheckedRows
    {
        get
        {
            if (_indexState is LockedRows rows) { return rows; }
            var state = new LockedRows(LiveIndexes);
            _indexState = state;
            return state;
        }
    }

    internal void ForgetCheckedRows()
    {
        if (_indexState is LockedRows rows) { _indexState = rows.Indexes; }
    }

    /// <summary>
    /// The live version of a clustered row, as it was found under the row's lock.
    /// </summary>
    /// <param name="Version">Its writer and step. The version that replaces it counts on from them.</param>
    /// <param name="Pointers">The values that end with it on pages of their own, or null.</param>
    internal readonly record struct CheckedRow(BTreeEntryVersion Version, List<SqlLargeValuePointer>? Pointers);

    [System.Diagnostics.DebuggerDisplay("Checked rows = {Entries.Count}")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(LockedRows.DebugView))]
    internal sealed class LockedRows
    {
        internal readonly Dictionary<SqlCatalogTable, List<SqlLiveIndex>> Indexes;
        internal readonly Dictionary<SqlRowId, CheckedRow> Entries = [];
        internal List<SqlLiveIndex>? Late;

        internal LockedRows(Dictionary<SqlCatalogTable, List<SqlLiveIndex>> indexes)
        {
            Indexes = indexes;
        }

        private sealed class DebugView
        {
            private readonly LockedRows _target;

            public DebugView(LockedRows target) => _target = target;

            public int Count => _target.Entries.Count;
        }
    }

    private HashSet<ulong>? _incomingLocks;
    internal HashSet<ulong> IncomingLocks => _incomingLocks ??= [];
    private HashSet<ulong>? _outgoingLocks;
    internal HashSet<ulong> OutgoingLocks => _outgoingLocks ??= [];

    private DatabaseKeyWriter? _keyWriter;
    internal DatabaseKeyWriter KeyWriter => _keyWriter ??= new DatabaseKeyWriter();

    // Every definition/lock-coverage claim was made while grants that may have just
    // been released were held. Rebuild all attempt-local caches after a wait.
    internal void ClearAfterCascadeRetry()
    {
        ForgetCheckedRows();
        _incoming?.Clear(); _parents?.Clear(); _bindings?.Clear(); _lookups?.Clear();
        if (_indexState is Dictionary<SqlCatalogTable, List<SqlLiveIndex>> indexes) { indexes.Clear(); }
        _incomingLocks?.Clear(); _outgoingLocks?.Clear();
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStatementReferences value)
        {
            _ = value;
        }
    }
}

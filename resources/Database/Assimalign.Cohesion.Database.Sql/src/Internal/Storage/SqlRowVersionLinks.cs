using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Open-storage row lineage. Only readers whose snapshots predate a replacement need its
/// link; no transaction or statement survives reopen, so this is not a persisted contract.
/// A link is usable only when its writer equals the locked predecessor's deleter stamp.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlRowVersionLinks")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(SqlRowVersionLinks.DebugView))]
internal sealed class SqlRowVersionLinks
{
    private readonly object _sync = new();
    private readonly Dictionary<ulong, Link> _links = [];
    private readonly Queue<(ulong Predecessor, Link Link)> _retired = [];

    private Dictionary<ulong, UndoScope>? _scopes;
    // Exact, lock-free admission for undo cleanup. Only writers that have used markers
    // populate this map; ordinary lineage keeps its original allocation/locking shape.
    private ConcurrentDictionary<ulong, ulong>? _undoLinks;
    internal int ForgetLockCount { get; private set; }

    internal bool HasUndoLink(ulong predecessor) => _undoLinks?.ContainsKey(predecessor) == true;

    internal void Forget(ulong predecessor, TransactionSequence writer = default)
    {
        RecordUndo(predecessor, writer);
        lock (_sync)
        {
            ForgetLockCount++;
            _links.Remove(predecessor);
            UntrackUndoLink(predecessor);
        }
    }

    internal void Add(ulong predecessor, ulong successor, TransactionSequence writer)
    {
        RecordUndo(predecessor, writer);
        lock (_sync)
        {
            UndoScope? scope = null;
            _scopes?.TryGetValue(writer.Value, out scope);
            var link = new Link(successor, writer);
            _links[predecessor] = link;
            if (scope is not null) { TrackUndoLink(predecessor, writer, scope); }
            if (scope?.Active == true) { scope.Retired.Add((predecessor, link)); }
            else { _retired.Enqueue((predecessor, link)); }
        }
    }

    internal void SetUndoScope(TransactionSequence writer, bool active, RecordSpaceVersionStore ledger)
    {
        lock (_sync)
        {
            if (active)
            {
                // Allocate before publication: failed marker creation must not leave
                // a scope whose presence directory was never initialized.
                var scopes = _scopes ?? new Dictionary<ulong, UndoScope>();
                var undoLinks = _undoLinks ?? new ConcurrentDictionary<ulong, ulong>();
                if (!scopes.TryGetValue(writer.Value, out var scope)) { scopes.Add(writer.Value, scope = new UndoScope(this, ledger)); }
                _scopes = scopes;
                _undoLinks = undoLinks;
                scope.Active = true;
            }
            else if (_scopes?.TryGetValue(writer.Value, out var scope) == true) { scope.Active = false; }
        }
    }

    internal void EndUndoScope(TransactionContext context)
    {
        lock (_sync)
        {
            if (_scopes is null || !_scopes.Remove(context.Sequence.Value, out var scope)) { return; }
            if (context.State == TransactionState.Committed)
            { foreach (var entry in scope.Retired) { _retired.Enqueue(entry); } }
            foreach (ulong predecessor in scope.Touched)
            { _undoLinks?.TryRemove(new KeyValuePair<ulong, ulong>(predecessor, context.Sequence.Value)); }
            if (_scopes.Count == 0) { _scopes = null; _undoLinks = null; }
        }
    }

    // Records what the predecessor has now as the key of one effect. The caller changes it next.
    private void RecordUndo(ulong predecessor, TransactionSequence writer)
    {
        if (Volatile.Read(ref _scopes) is null) { return; }
        UndoScope? scope;
        lock (_sync)
        {
            if (_scopes?.TryGetValue(writer.Value, out scope) != true || !scope!.Active) { return; }
            scope.Capture(_links.TryGetValue(predecessor, out var before) ? before : null);
        }
        // The ledger can write a temporary file here. Readers of the links do not wait for it.
        scope.Record(predecessor, writer);
    }

    private void Restore(ulong predecessor, Link? before, int retired, TransactionSequence writer, UndoScope scope)
    {
        lock (_sync)
        {
            if (before is { } link)
            {
                _links[predecessor] = link;
                TrackUndoLink(predecessor, writer, scope);
            }
            else { _links.Remove(predecessor); UntrackUndoLink(predecessor); }
            if (scope.Retired.Count > retired) { scope.Retired.RemoveRange(retired, scope.Retired.Count - retired); }
        }
    }

    private void TrackUndoLink(ulong predecessor, TransactionSequence writer, UndoScope scope)
    {
        if (_scopes?.ContainsKey(writer.Value) != true) { return; }
        UntrackUndoLink(predecessor);
        scope.Touched.Add(predecessor);
        _undoLinks![predecessor] = writer.Value;
    }

    private void UntrackUndoLink(ulong predecessor)
    {
        if (_undoLinks?.TryRemove(predecessor, out var owner) == true && _scopes?.TryGetValue(owner, out var scope) == true)
        { scope.Touched.Remove(predecessor); }
    }

    internal int RetainedCount
    {
        get { lock (_sync) { int count = _retired.Count; if (_scopes is not null) { foreach (var scope in _scopes.Values) { count += scope.Retired.Count; } } return count; } }
    }

    // The links that one writer changed under its undo markers, and the adapter of their before-images.
    [System.Diagnostics.DebuggerDisplay("UndoScope")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(UndoScope.DebugView))]
    private sealed class UndoScope : RecordVersionIndex
    {
        private readonly SqlRowVersionLinks _links;
        private readonly RecordSpaceVersionStore _ledger;
        // The retired count, then the successor and the writer of the link, if there was one. The
        // ledger copies it, and a writer changes one link at a time.
        private readonly byte[] _before = new byte[sizeof(int) + 2 * sizeof(ulong)];
        private int _size;

        internal UndoScope(SqlRowVersionLinks links, RecordSpaceVersionStore ledger)
            : base(restoresEntries: true)
        {
            _links = links;
            _ledger = ledger;
        }

        internal bool Active { get; set; }
        internal List<(ulong Predecessor, Link Link)> Retired { get; } = new();
        internal HashSet<ulong> Touched { get; } = new();

        internal void Capture(Link? before)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_before, Retired.Count);
            _size = sizeof(int);
            if (before is not { } link) { return; }
            BinaryPrimitives.WriteUInt64LittleEndian(_before.AsSpan(sizeof(int)), link.Successor);
            BinaryPrimitives.WriteUInt64LittleEndian(_before.AsSpan(sizeof(int) + sizeof(ulong)), link.Writer.Value);
            _size = _before.Length;
        }

        internal void Record(ulong predecessor, TransactionSequence writer)
            => _ledger.RecordIndexEntryCreated(writer, this, _before.AsMemory(0, _size), predecessor);

        protected override void OnEntryRolledBackCore(ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer)
        {
            Link? before = key.Length == sizeof(int) ? null
                : new Link(BinaryPrimitives.ReadUInt64LittleEndian(key.Span[sizeof(int)..]),
                    new TransactionSequence(BinaryPrimitives.ReadUInt64LittleEndian(key.Span[(sizeof(int) + sizeof(ulong))..])));
            _links.Restore(entryReference, before, BinaryPrimitives.ReadInt32LittleEndian(key.Span), writer, this);
        }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            OnEntryRolledBackCore(key, entryReference, writer);
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        private sealed class DebugView { public DebugView(UndoScope value) { _ = value; } }
    }

    internal bool TryGet(ulong predecessor, TransactionSequence deleter, out ulong successor)
    {
        lock (_sync)
        {
            if (_links.TryGetValue(predecessor, out var link) && link.Writer == deleter)
            {
                successor = link.Successor;
                return true;
            }
        }
        successor = 0;
        return false;
    }

    internal void Prune(TransactionSequence bound, CancellationToken cancellationToken = default)
    {
        // Drain all eligible work, but never monopolize the monitor after a long snapshot.
        // Releasing between batches also lets a writer publish its link without keeping
        // the coordinator apply gate behind the entire maintenance backlog.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int removed = 0;
            lock (_sync)
            {
                // Publication need not follow writer order. A newer head may retain older
                // links conservatively until the horizon passes it, never remove one early.
                while (removed < 1024 && _retired.TryPeek(out var entry) && entry.Link.Writer < bound)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _retired.Dequeue();
                    if (_links.TryGetValue(entry.Predecessor, out var current) && current == entry.Link)
                    { _links.Remove(entry.Predecessor); UntrackUndoLink(entry.Predecessor); }
                    removed++;
                }
                if (removed < 1024)
                {
                    // Hysteresis avoids repeatedly copying growing/steady-state storage.
                    // Trim under the same monitor as publication and lookup.
                    if (_links.EnsureCapacity(0) > 1024 && _links.Count < _links.EnsureCapacity(0) / 4)
                    { _links.TrimExcess(); }
                    if (_retired.EnsureCapacity(0) > 1024 && _retired.Count < _retired.EnsureCapacity(0) / 4)
                    { _retired.TrimExcess(); }
                }
            }
            if (removed < 1024) { return; }
        }
    }

    internal int Count { get { lock (_sync) { return _links.Count; } } }

    private readonly record struct Link(ulong Successor, TransactionSequence Writer);

    private sealed class DebugView
    {
        public DebugView(SqlRowVersionLinks value) { _ = value; }
    }
}

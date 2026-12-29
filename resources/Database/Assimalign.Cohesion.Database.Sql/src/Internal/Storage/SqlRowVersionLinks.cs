using System;
using System.Buffers.Binary;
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
    private readonly Dictionary<SqlRowId, Link> _links = [];
    private readonly Queue<(SqlRowId Predecessor, Link Link)> _retired = [];

    private Dictionary<ulong, UndoScope>? _scopes;
    internal int ForgetLockCount { get; private set; }

    // Whether undo has to forget the link: a writer that has used markers can write the row again.
    // While no such writer is active, the answer takes no lock.
    internal bool HasUndoLink(SqlRowId predecessor)
    {
        if (Volatile.Read(ref _scopes) is null) { return false; }
        lock (_sync) { return _links.TryGetValue(predecessor, out var link) && _scopes?.ContainsKey(link.Writer.Value) == true; }
    }

    internal void Forget(SqlRowId predecessor, TransactionSequence writer = default)
    {
        RecordUndo(predecessor, writer, forgets: true);
        lock (_sync)
        {
            ForgetLockCount++;
            _links.Remove(predecessor);
        }
    }

    internal void Add(SqlRowId predecessor, SqlRowId successor, TransactionSequence writer)
    {
        RecordUndo(predecessor, writer);
        lock (_sync)
        {
            UndoScope? scope = null;
            _scopes?.TryGetValue(writer.Value, out scope);
            var link = new Link(successor, writer);
            _links[predecessor] = link;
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
                var scopes = _scopes ?? new Dictionary<ulong, UndoScope>();
                if (!scopes.TryGetValue(writer.Value, out var scope)) { scopes.Add(writer.Value, scope = new UndoScope(this, ledger)); }
                _scopes = scopes;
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
            if (_scopes.Count == 0) { _scopes = null; }
        }
    }

    // Records what the predecessor has now as the key of one effect. The caller changes it next.
    // To forget a link that is not there has no effect.
    private void RecordUndo(SqlRowId predecessor, TransactionSequence writer, bool forgets = false)
    {
        if (Volatile.Read(ref _scopes) is null) { return; }
        UndoScope? scope;
        lock (_sync)
        {
            if (_scopes?.TryGetValue(writer.Value, out scope) != true || !scope!.Active) { return; }
            bool exists = _links.TryGetValue(predecessor, out var before);
            if (forgets && !exists) { return; }
            scope.Capture(exists ? before : null);
        }
        // The ledger can write a temporary file here. Readers of the links do not wait for it.
        scope.Record(predecessor, writer);
    }

    private void Restore(SqlRowId predecessor, Link? before, int retired, UndoScope scope)
    {
        lock (_sync)
        {
            if (before is { } link) { _links[predecessor] = link; }
            else { _links.Remove(predecessor); }
            if (scope.Retired.Count > retired) { scope.Retired.RemoveRange(retired, scope.Retired.Count - retired); }
        }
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
        internal List<(SqlRowId Predecessor, Link Link)> Retired { get; } = new();

        internal void Capture(Link? before)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_before, Retired.Count);
            _size = sizeof(int);
            if (before is not { } link) { return; }
            BinaryPrimitives.WriteUInt64LittleEndian(_before.AsSpan(sizeof(int)), link.Successor.Number);
            BinaryPrimitives.WriteUInt64LittleEndian(_before.AsSpan(sizeof(int) + sizeof(ulong)), link.Writer.Value);
            _size = _before.Length;
        }

        internal void Record(SqlRowId predecessor, TransactionSequence writer)
            => _ledger.RecordIndexEntryCreated(writer, this, _before.AsMemory(0, _size), predecessor.Number);

        protected override void OnEntryRolledBackCore(ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer)
        {
            Link? before = key.Length == sizeof(int) ? null
                : new Link(new SqlRowId(BinaryPrimitives.ReadUInt64LittleEndian(key.Span[sizeof(int)..])),
                    new TransactionSequence(BinaryPrimitives.ReadUInt64LittleEndian(key.Span[(sizeof(int) + sizeof(ulong))..])));
            _links.Restore(new SqlRowId(entryReference), before, BinaryPrimitives.ReadInt32LittleEndian(key.Span), this);
        }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            OnEntryRolledBackCore(key, entryReference, writer);
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        private sealed class DebugView { public DebugView(UndoScope value) { _ = value; } }
    }

    internal bool TryGet(SqlRowId predecessor, TransactionSequence deleter, out SqlRowId successor)
    {
        lock (_sync)
        {
            if (_links.TryGetValue(predecessor, out var link) && link.Writer == deleter)
            {
                successor = link.Successor;
                return true;
            }
        }
        successor = default;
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
                    { _links.Remove(entry.Predecessor); }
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

    private readonly record struct Link(SqlRowId Successor, TransactionSequence Writer);

    private sealed class DebugView
    {
        public DebugView(SqlRowVersionLinks value) { _ = value; }
    }
}

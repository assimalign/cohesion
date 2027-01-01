using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Statement grant and reference ownership for window input, sorts, computed cells and partition state.</summary>
[System.Diagnostics.DebuggerDisplay("SqlWindowMemory")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal partial class SqlWindowMemory : IDisposable
{
    private static readonly AsyncLocal<SqlWindowMemory?> _recursive = new();
    private readonly SqlWindowMemory? _previous;
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private long _reserved;
    private Entry[] _entries = [];
    private int[] _buckets = [];
    private int _count;
    private int _free = -1;
    private Dictionary<object?[], int>? _partitionRows;
    private long _partitionRowBytes;
    private int _partitionRowCapacity;
    private readonly bool _statementBudgetOnly;

    internal SqlWindowMemory(SqlStatementMetrics metrics, long budget, bool statementBudgetOnly = false)
    {
        _metrics = metrics;
        _budget = budget;
        _statementBudgetOnly = statementBudgetOnly;
        metrics.ReusableLedger?.TrimLedger();
        Reserve(1024);
        // Only recursive scratch follows the async reader across MoveNextAsync.
        if (statementBudgetOnly)
        {
            _previous = _recursive.Value;
            _recursive.Value = this;
        }
    }

    internal static SqlWindowMemory? Current => _recursive.Value;
    internal static SqlWindowMemory? RecursiveFor(SqlStatementMetrics? metrics)
        => Current is { } memory && ReferenceEquals(memory._metrics, metrics) ? memory : null;

    internal SqlStatementMetrics Metrics => _metrics;
    internal bool ProjectingResult { get; set; }
    internal bool PreparingArguments { get; set; }

    internal void ReleaseSubquery(object?[] values)
    {
        // An aggregate may hold the argument after the expression frame advances.
        if (_partitionRows?.ContainsKey(values) != true) { ReleaseRow(values); }
    }

    internal bool AwaitingOutput => this is Stage { Output: not null };

    // Keep stage-specific fields out of every recursive reader's scratch.
    internal class Stage : SqlWindowMemory
    {
        internal Stage(SqlStatementMetrics metrics, long budget) : base(metrics, budget) { }

        // Only independent slots first evaluated by a window expression need a
        // transfer back to the statement. The input never registers a slot here.
        internal List<SqlSubqueryBinding>? DeferredValues { get; private set; }

        internal void RetainSubquery(SqlSubqueryBinding query, object?[] values)
        {
            if (query.IsCorrelated) { RetainResult(values, transient: PreparingArguments); return; }
            RetainResult(values, transient: false);
            if (query.IsRowCount) { return; }
            try { Reserve(32); }
            catch { ReleaseRow(values); throw; }
            (DeferredValues ??= []).Add(query);
        }

        // An expression of the window or of its output can run only once, so the window
        // cannot start again from a file after that.
        internal bool RunsOnce { get; set; }

        // The window cannot use a file, so the rows that its input leaves in one come back.
        internal bool ReadsInputBack { get; init; }

        internal SqlExecutionException? SpillRefusal { get; private set; }
        internal void RecordSpillRefusal(SqlExecutionException failure) => SpillRefusal ??= failure;

        // The planner gives the window input a dedicated pass-through projection.
        // Only its output collector can take this handoff. A staged group or join can
        // run other plans first, including another window with its own handoff.
        internal IReadOnlyList<SqlProjection>? Output { get; private set; }
        private Stage? _outerOutput;

        internal void ExpectOutput(IReadOnlyList<SqlProjection> projections)
        {
            Metrics.ReusableLedger?.TrimLedger();
            Output = projections;
            _outerOutput = Metrics.PendingWindowOutput;
            Metrics.PendingWindowOutput = this;
        }

        internal void CancelOutput()
        {
            if (Output is null) { return; }
            Metrics.PendingWindowOutput = _outerOutput;
            _outerOutput = null;
            Output = null;
        }
    }

    internal static Stage? OutputFor(SqlStatementMetrics? metrics, IReadOnlyList<SqlProjection> projections)
        => metrics?.PendingWindowOutput is { } pending && ReferenceEquals(pending.Output, projections)
            ? pending : null;

    internal static Stage? TakeOutput(SqlStatementMetrics? metrics, IReadOnlyList<SqlProjection> projections)
    {
        var memory = OutputFor(metrics, projections);
        memory?.CancelOutput();
        return memory;
    }

    internal void Reserve(long bytes)
    {
        if (this is Positional { Credit: > 0 } transfer)
        {
            long used = Math.Min(transfer.Credit, bytes);
            transfer.Credit -= used;
            bytes -= used;
            if (bytes == 0) { return; }
        }
        if (_metrics.ReusableLedger is { } spare && bytes > _budget - _metrics.HashMemoryBytes) { spare.TrimLedger(); }
        RefuseWindow(bytes);
        _metrics.ReserveHashMemory(bytes, _budget);
        _reserved += bytes;
    }
    internal void Release(long bytes) { _metrics.ReleaseHashMemory(bytes); _reserved -= bytes; }

    // The SELECT gives its memory back in time. Without it the window is what does not fit.
    private void RefuseWindow(long bytes)
    {
        if (!_statementBudgetOnly && bytes > _budget - (_metrics.HashMemoryBytes - _metrics.PlainSelectMemoryBytes))
        { throw new SqlExecutionException("CS05079", string.Format(CultureInfo.CurrentCulture, ErrorMessages.WindowMemoryBudget, _budget)); }
    }

    // The bytes of the statement that are not the window's own.
    internal long OtherBytes => _metrics.HashMemoryBytes - _reserved;

    // The limit of the statement. It bounds what a sort of the window keeps for repeated values.
    internal long SortBudget => _budget;

    // What a row needs here at least. Its numbers and flags may share their values with other rows.
    internal static long LeastRowBytes(object?[] row)
    {
        long bytes = ObjectBytes(row);
        foreach (var value in row) { if (value is string or byte[] or SqlArray or SqlJsonbValue) { bytes += ObjectBytes(value); } }
        return bytes;
    }

    // Refuses before the first value when the coming values and the other bytes do not fit.
    // The table grows at once, so no later value has to pay for the old and the new one.
    internal void Require(long objects, long bytes)
    {
        // The table waits for its values now. No other owner may trim it.
        if (ReferenceEquals(_metrics.ReusableLedger, this)) { _metrics.ReusableLedger = null; }
        long slots = Math.Max(_entries.Length, (long)BitOperations.RoundUpToPowerOf2((ulong)(_count + objects)));
        bool grows = slots > _entries.Length;
        long request = bytes + LedgerBytes(slots) - LedgerBytes(_entries.Length);
        if (grows) { request = Math.Max(request, LedgerBytes(slots)); }
        if (request > _metrics.AvailableWithSeenWorkspace(_budget, request))
        { RefuseWindow(request); throw SqlExecutionException.StatementMemoryBudget(_budget); }
        if (grows) { ResizeLedger(checked((int)slots)); }
    }

    // Aliased boxes, text and binary payloads own one allocation, regardless of the
    // number of keys, navigation results or aggregate caches retaining a reference.
    internal void Retain(object?[] row)
    {
        if (this is Positional { Active: true } positional) { positional.RetainRow(row); }
        else { RetainResult(row, transient: _partitionRows is not null); }
    }

    private void RetainResult(object?[] row, bool transient)
    {
        RetainValue(row);
        int retained = 0;
        try
        {
            for (; retained < row.Length; retained++) { if (row[retained] is { } value) { RetainValue(value); } }
            if (transient && _partitionRows is { } rows)
            {
                if (rows.TryGetValue(row, out int references)) { rows[row] = references + 1; return; }
                if (rows.Count == _partitionRowCapacity)
                {
                    int capacity = _partitionRowCapacity == 0 ? 4 : checked(_partitionRowCapacity * 2);
                    // Dictionary entries/buckets use less than 64 B per requested slot,
                    // including prime-capacity rounding. Charge old/new overlap first.
                    long next = 64L * capacity;
                    Reserve(next);
                    long old = 64L * _partitionRowCapacity;
                    rows.EnsureCapacity(capacity);
                    _partitionRowCapacity = capacity;
                    Release(old);
                    _partitionRowBytes += next - old;
                }
                rows.Add(row, 1);
            }
        }
        catch
        {
            for (int i = 0; i < retained; i++) { if (row[i] is { } value) { ReleaseValue(value); } }
            ReleaseValue(row);
            throw;
        }
    }

    internal void BeginPartition()
    {
        Reserve(64);
        _partitionRowBytes = 64;
        _partitionRows = new(ReferenceEqualityComparer.Instance);
    }

    internal void EndPartition()
    {
        var rows = _partitionRows!;
        _partitionRows = null;
        foreach (var entry in rows)
        {
            rows.Remove(entry.Key);
            for (int reference = 0; reference < entry.Value; reference++) { ReleaseRow(entry.Key); }
        }
        Release(_partitionRowBytes);
        _partitionRowBytes = 0;
        _partitionRowCapacity = 0;
    }

    internal void ReleaseRow(object?[] row)
    {
        if (this is Positional { Active: true } positional) { positional.DropRow(row); return; }
        // Drop the cleanup owner's reference before releasing its ledger ownership.
        // Removal is O(1), including bounded collectors repeatedly replacing rows.
        if (_partitionRows is { } rows && rows.TryGetValue(row, out int references))
        {
            if (references == 1) { rows.Remove(row); }
            else { rows[row] = references - 1; }
        }
        if (Find(row) < 0) { return; }
        foreach (var value in row) { if (value is not null) { ReleaseValue(value); } }
        ReleaseValue(row);
    }

    internal void RetainValue(object value)
    {
        int at = Find(value);
        if (at >= 0) { _entries[at].References++; return; }
        long bytes = PayloadBytes(value);
        Reserve(bytes);
        try { if (_free < 0 && _count == _entries.Length) { Grow(); } }
        catch { Release(bytes); throw; }
        int bucket = Bucket(value);
        if (_free >= 0) { at = _free; _free = _entries[at].Next; }
        else
        {
            at = _count++;
            if (_count > _entries.Length / 2 && ReferenceEquals(_metrics.ReusableLedger, this)) { _metrics.ReusableLedger = null; }
        }
        _entries[at] = new(value, _buckets[bucket], 1);
        _buckets[bucket] = at;
        if (value is SqlCharacter character)
        {
            bool retained = false;
            try { RetainValue(character.Value); retained = true; RetainValue(character.Text); }
            catch
            {
                if (retained) { ReleaseValue(character.Value); }
                ReleaseValue(value, children: false); throw;
            }
        }
    }

    internal void ReleaseValue(object value) => ReleaseValue(value, children: true);

    private void ReleaseValue(object value, bool children)
    {
        int at = Find(value);
        if (at < 0) { return; }
        if (--_entries[at].References > 0) { return; }
        int bucket = Bucket(value);
        if (_buckets[bucket] == at) { _buckets[bucket] = _entries[at].Next; }
        else
        {
            int previous = _buckets[bucket];
            while (_entries[previous].Next != at) { previous = _entries[previous].Next; }
            _entries[previous].Next = _entries[at].Next;
        }
        _entries[at] = new(null, _free, 0);
        _free = at;
        Release(PayloadBytes(value));
        if (children && value is SqlCharacter character) { ReleaseValue(character.Value); ReleaseValue(character.Text); }
    }

    private int Bucket(object value) => RuntimeHelpers.GetHashCode(value) & (_buckets.Length - 1);
    internal bool OwnsPayload(object? value) => value is not null && Find(value) >= 0;

    private int Find(object value)
    {
        if (_buckets.Length == 0) { return -1; }
        int at = _buckets[Bucket(value)];
        while (at >= 0)
        {
            if (ReferenceEquals(_entries[at].Value, value)) { return at; }
            at = _entries[at].Next;
        }
        return -1;
    }

    // Entry is one reference and two Int32s (16 B), bucket is Int32 (4 B).
    private static long LedgerBytes(long size) => size == 0 ? 0 : 48L + 20L * size;

    private void Grow() => ResizeLedger(_entries.Length == 0 ? 16 : checked(_entries.Length * 2));

    private void ResizeLedger(int size)
    {
        // Both old and new arrays are charged during the copy.
        Reserve(LedgerBytes(size));
        var entries = new Entry[size];
        var buckets = new int[size];
        Array.Fill(buckets, -1);
        Array.Copy(_entries, entries, _count);
        for (int i = 0; i < _count; i++)
        {
            if (entries[i].Value is not { } value) { continue; }
            int bucket = RuntimeHelpers.GetHashCode(value) & (size - 1);
            entries[i].Next = buckets[bucket];
            buckets[bucket] = i;
        }
        long old = LedgerBytes(_entries.Length);
        _entries = entries; _buckets = buckets;
        Release(old);
    }

    private long PayloadBytes(object value)
        => this is Positional { Active: true } && value is not SqlCharacter
            ? SqlHashJoinTable.ValueBytes(value) : ObjectBytes(value);

    private static long ObjectBytes(object value) => value switch
    {
        // Include the reference-buffer capacity/growth allowance owned by a buffered row.
        object?[] array => 48L + 8L * array.Length,
        string text => (24L + 2L * text.Length + 7) & ~7L,
        byte[] binary => (24L + binary.Length + 7) & ~7L,
        SqlCharacter => 32L,
        SqlArray array => array.Size,
        SqlJsonbValue jsonb => SqlHashJoinTable.ValueBytes(jsonb),
        decimal or DateTimeOffset or Guid => 32L,
        _ => 24L,
    };

    public void Dispose()
    {
        if (this is Stage stage) { stage.CancelOutput(); }
        if (ReferenceEquals(_metrics.ReusableLedger, this)) { _metrics.ReusableLedger = null; }
        if (_statementBudgetOnly) { _recursive.Value = _previous; }
        _entries = []; _buckets = []; _partitionRows = null;
        _metrics.ReleaseHashMemory(_reserved);
        _reserved = 0;
    }

    internal void Reset()
    {
        _partitionRows = null;
        PreparingArguments = false;
        Array.Clear(_entries, 0, _count);
        Array.Fill(_buckets, -1);
        _count = 0; _free = -1; _partitionRowBytes = 0; _partitionRowCapacity = 0;
        Release(_reserved - 1024 - LedgerBytes(_entries.Length));
        if (_entries.Length != 0)
        {
            if (_metrics.ReusableLedger is { } other && !ReferenceEquals(other, this)) { other.TrimLedger(); }
            _metrics.ReusableLedger = this;
            CheckLedgerHeadroom(0);
        }
    }

    // Reuse cannot change admission or the statement peak. Until this pass needs
    // the full pair, leave room below the previous peak for the largest old pair
    // that a fresh ledger would overlap when growing to this size. This also
    // guarantees space to downsize before a wider row or another owner needs it.
    internal void CheckLedgerHeadroom(long bytes)
    {
        long overlap = _entries.Length <= 16 ? 0 : LedgerBytes(_entries.Length / 2);
        if (bytes + overlap > _metrics.PeakHashMemoryBytes - _metrics.HashMemoryBytes) { TrimLedger(); }
    }

    internal void TrimLedger()
    {
        _metrics.ReusableLedger = null;
        if (_count == 0)
        {
            long bytes = LedgerBytes(_entries.Length);
            _entries = []; _buckets = [];
            Release(bytes);
            return;
        }

        // _count includes free slots, just as it does on the growth path.
        int size = Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)_count));
        if (size < _entries.Length) { ResizeLedger(size); }
    }

    private record struct Entry(object? Value, int Next, int References);

    private sealed class DebugView
    {
        public DebugView(SqlWindowMemory value) { _ = value; }
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A statement-owned chained hash table with explicit allocation reservations.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlHashJoinTable")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlHashJoinTable.DebugView))]
internal sealed class SqlHashJoinTable : IDisposable
{
    private readonly SqlHashJoinPath _keys;
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly bool _trackUnmatched;
    // The first probe links the entries into their buckets.
    private bool _isLinked;
    // The optional evaluator slot becomes the spill owner only after failed admission.
    // Ordinary tables retain their original size, arrays and reservation boundaries.
    private object? _state;
    private bool[] _matched = [];
    private int[] _buckets = [];
    private Entry[] _entries = [];
    private int _count;
    private long _reserved;

    internal const long HeaderBytes = 104;

    // Decide while the resident prefix is intact. The sorter sees the largest
    // encoded and decoded row, including the row that crossed the grant.
    internal bool NeedsRoom(object?[] current, CancellationToken token)
    {
        if (IsSpilled || _budget < 262144) { return false; }
        int bound = Math.Min(SqlTempRowCodec.InitialBufferBytes, SqlTempSort.Bound(_budget));
        long decoded = 0;
        for (int i = 0; i <= _count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = i == _count ? current : _entries[i].Row;
            if (!SqlTempRowCodec.TryGetSpillLength(row, _metrics, _budget, out int length)) { return false; }
            bound = Math.Max(bound, length + 48);
            decoded = Math.Max(decoded, SqlTempRowCodec.DecodedBytes(row) + 24 + 8L * row.Length);
        }
        long needed = SqlHashJoinSpill.MinimumBuildBytes(bound, decoded, _keys.InnerOrdinals.Length)
            - (_reserved - HeaderBytes);
        return needed > _metrics.RemainingHashMemory(_budget, needed);
    }

    internal bool IsSpilled => _state is SqlHashJoinSpill;

    internal SqlHashJoinTable(SqlHashJoinPath keys, SqlStatementMetrics metrics, long budget,
        bool trackUnmatched = false, SqlExpressionEvaluator? evaluator = null)
    {
        _keys = keys;
        _metrics = metrics;
        _budget = budget;
        _trackUnmatched = trackUnmatched;
        _state = evaluator;
        Reserve(HeaderBytes); // aligned object, including tracking/evaluator fields
    }

    private SqlExpressionEvaluator Evaluator => _state is SqlHashJoinSpill spill
        ? spill.Evaluator! : (SqlExpressionEvaluator)_state!;

    internal object?[] PrepareBuild(object?[] row, bool borrowed = false)
        => _keys.InnerExpressions is { } expressions
            ? SqlHashJoinPath.Materialize(row, _keys.InnerOrdinals, expressions, Evaluator, borrowed) : row;

    internal void Add(object?[] row, CancellationToken cancellationToken)
        => AddPrepared(PrepareBuild(row), cancellationToken);

    internal void AddPrepared(object?[] row, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_state is SqlHashJoinSpill spill) { spill.Add(row, cancellationToken); return; }
        bool hasKey = _keys.TryHash(row, _keys.InnerOrdinals, out int hash);
        AddHashed(row, hasKey, hash);
    }

    private void AddHashed(object?[] row, bool hasKey, int hash)
    {
        if (!hasKey && !_trackUnmatched) { return; }
        if (_count == _entries.Length) { Grow(); }
        var memory = _metrics.DmlMemory(_budget);
        memory?.HashRow(row, adding: true);
        try { Reserve(RowBytes(row)); }
        catch (SqlExecutionException) when (memory is not null)
        {
            memory.HashRow(row, adding: false);
            throw;
        }
        // -2 is outside every collision chain: NULL keys must be retained by FULL,
        // but can never be probed or linked into a bucket.
        _entries[_count++] = hasKey ? new(hash, -1, row) : new(0, -2, row);
        _isLinked = false;
    }

    // The last entry comes first, and each one goes in front of its bucket. So a chain keeps
    // the order in which the rows were added, and so do the rows of one key in the result.
    private void Link(CancellationToken cancellationToken)
    {
        if (_isLinked) { return; }
        Array.Clear(_buckets);
        for (int i = _count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ref var entry = ref _entries[i];
            if (entry.Next == -2) { continue; }
            int bucket = (int)((uint)entry.Hash % (uint)_buckets.Length);
            entry.Next = _buckets[bucket] - 1;
            _buckets[bucket] = i + 1;
        }
        _isLinked = true;
    }

    internal IEnumerable<object?[]> Probe(object?[] outer, CancellationToken cancellationToken,
        SqlDatabaseSession? owner = null, SqlJoinStep? step = null)
    {
        // Without a build row there is no pair, and a key that can fail is not evaluated.
        if (_count == 0 && !IsSpilled) { return []; }
        if (_keys.OuterExpressions is not null) { outer = PrepareProbe(outer, owner, step, cancellationToken); }
        if (_state is SqlHashJoinSpill spill) { return spill.ProbeRows(outer, cancellationToken); }
        Link(cancellationToken);
        return ProbeMemory(outer, cancellationToken);
    }

    private IEnumerable<object?[]> ProbeMemory(object?[] outer, CancellationToken cancellationToken)
    {
        // Keep the ordinary flat-join row iterator allocation unchanged. FULL's caller
        // uses entry ordinals below so ON success can mark an individual duplicate.
        if (_keys.OuterExpressions is not null) { ReserveProbe(_keys, outer, _metrics, _budget); }
        try
        {
            if (_count == 0 || !_keys.TryHash(outer, _keys.OuterOrdinals, out int hash)) { yield break; }
            int at = _buckets[(int)((uint)hash % (uint)_buckets.Length)] - 1;
            while (at >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = _entries[at];
                if (entry.Hash == hash && (!_keys.Computed || _keys.EqualKeys(outer, entry.Row)))
                {
                    yield return entry.Row;
                    if (_state is SqlHashJoinSpill moved)
                    {
                        // A later level needed this table's space while we were
                        // suspended. Entries of a hash retain their build order.
                        foreach (int next in moved.Probe(outer, cancellationToken, at))
                        { yield return moved.RowAt(next); }
                        yield break;
                    }
                }
                at = _entries[at].Next;
            }
        }
        finally
        {
            if (_keys.OuterExpressions is not null) { ReleaseProbe(_keys, outer, _metrics); }
        }
    }

    internal object?[] RowAt(int entry) => _state is SqlHashJoinSpill spill ? spill.RowAt(entry) : _entries[entry].Row;

    internal void MarkMatched(int entry)
    { if (_state is SqlHashJoinSpill spill) { spill.MarkMatched(entry); } else { _matched[entry] = true; } }

    internal bool IsMatched(int entry) => _matched[entry];

    internal IEnumerable<object?[]> Unmatched(CancellationToken cancellationToken)
        => _state is SqlHashJoinSpill spill ? spill.Unmatched(cancellationToken) : UnmatchedMemory(cancellationToken);

    private IEnumerable<object?[]> UnmatchedMemory(CancellationToken cancellationToken)
    {
        for (int i = 0; i < _count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_matched[i]) { yield return _keys.UnmatchedRow(_entries[i].Row); }
        }
    }

    internal IEnumerable<int> ProbeEntries(object?[] outer, CancellationToken cancellationToken,
        SqlDatabaseSession? owner = null, SqlJoinStep? step = null)
    {
        if (_count == 0 && !IsSpilled) { return []; }
        if (_keys.OuterExpressions is not null) { outer = PrepareProbe(outer, owner, step, cancellationToken); }
        if (_state is SqlHashJoinSpill spill) { return spill.Probe(outer, cancellationToken); }
        Link(cancellationToken);
        return ProbeMemoryEntries(outer, cancellationToken);
    }

    private IEnumerable<int> ProbeMemoryEntries(object?[] outer, CancellationToken cancellationToken)
    {
        if (_keys.OuterExpressions is not null) { ReserveProbe(_keys, outer, _metrics, _budget); }
        try
        {
            if (_count == 0 || !_keys.TryHash(outer, _keys.OuterOrdinals, out int hash)) { yield break; }
            int at = _buckets[(int)((uint)hash % (uint)_buckets.Length)] - 1;
            while (at >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = _entries[at];
                if (entry.Hash == hash && (!_keys.Computed || _keys.EqualKeys(outer, entry.Row))) { yield return at; }
                at = entry.Next;
            }
        }
        finally
        {
            if (_keys.OuterExpressions is not null) { ReleaseProbe(_keys, outer, _metrics); }
        }
    }

    // The first wide probe may cross the grant after a fitting build and
    // earlier matches. Choose the iterator only after that possible handoff.
    private object?[] PrepareProbe(object?[] outer, SqlDatabaseSession? owner, SqlJoinStep? step, CancellationToken token)
    {
        if (_state is SqlHashJoinSpill spill) { spill.Seal(token); }
        try
        {
            var probe = SqlHashJoinPath.Materialize(outer, _keys.OuterOrdinals, _keys.OuterExpressions!, Evaluator);
            if (owner is not null && _count != 0 && _budget >= 262144)
            {
                long bytes = ProbeBytes(_keys, probe);
                if (bytes <= _budget && bytes > _metrics.RemainingHashMemory(_budget, bytes))
                {
                    Spill(owner, null, token, probeBytes: bytes);
                    if (_metrics.IsAnalyzing && step is not null) { _metrics.RecordHashSpillStatus(step, true); }
                }
            }
            return probe;
        }
        catch
        {
            // Normalized inputs are also owned by the select buffer. Restore
            // its original cells before the buffer releases their charges.
            SqlHashJoinPath.ClearKeys(outer, _keys.OuterOrdinals, _keys.OuterExpressions!);
            throw;
        }
    }

    internal static void ReserveProbe(SqlHashJoinPath keys, object?[] probe, SqlStatementMetrics metrics, long budget)
    {
        try { metrics.ReserveHashMemory(ProbeBytes(keys, probe), budget); }
        catch
        {
            SqlHashJoinPath.ClearKeys(probe, keys.OuterOrdinals, keys.OuterExpressions!);
            throw;
        }
    }

    internal static void ReleaseProbe(SqlHashJoinPath keys, object?[] probe, SqlStatementMetrics metrics)
    {
        metrics.ReleaseHashMemory(ProbeBytes(keys, probe));
        SqlHashJoinPath.ClearKeys(probe, keys.OuterOrdinals, keys.OuterExpressions!);
    }

    private static long ProbeBytes(SqlHashJoinPath keys, object?[] probe)
    {
        long bytes = 0;
        bool expanded = false;
        for (int i = 0; i < keys.OuterOrdinals.Length; i++)
        {
            if (keys.OuterExpressions![i] is SqlBoundColumn) { continue; }
            int ordinal = keys.OuterOrdinals[i];
            expanded |= ordinal < 0;
            bytes += ValueBytes(probe[SqlHashJoinPath.Slot(ordinal, probe.Length)]);
        }
        return bytes + (expanded ? 24 + 8L * probe.Length : 0);
    }

    private void Grow()
    {
        int capacity = _entries.Length == 0 ? 16 : checked(_entries.Length * 2);
        long bytes = ArrayBytes(capacity);
        Reserve(bytes); // charge both old and new arrays during growth
        var buckets = new int[capacity];
        var entries = new Entry[capacity];
        var matched = _trackUnmatched ? new bool[capacity] : [];
        Array.Copy(_entries, entries, _count);
        if (_trackUnmatched) { Array.Copy(_matched, matched, _count); }
        long old = _entries.Length == 0 ? 0 : ArrayBytes(_entries.Length);
        _entries = entries;
        _buckets = buckets;
        _matched = matched;
        _reserved -= old;
        _metrics.ReleaseHashMemory(old);
    }

    private long ArrayBytes(int capacity) => 48L + 20L * capacity + (_trackUnmatched ? 24L + ((capacity + 7L) & ~7L) : 0);

    internal static long RowBytes(object?[] row)
    {
        long bytes = 24L + 8L * row.Length;
        foreach (object? value in row)
        {
            bytes += ValueBytes(value);
        }
        return bytes;
    }

    internal static long ValueBytes(object? value) => value switch
    {
        null => 0,
        string text => (24L + 2L * text.Length + 7) & ~7L,
        byte[] binary => ((24L + binary.Length + 7) & ~7L) + (SqlBinaryValue.IsApplicationValue(binary) ? 128 : 0),
        SqlEnumValue label => 112L + ValueBytes(label.TypeName) + ValueBytes(label.Label.Text) + label.Label.Key.Length,
        DatabaseGeography geography => 24 + SqlSpatial.RetainedBytes(geography.Geometry),
        DatabaseGeometry geometry => SqlSpatial.RetainedBytes(geometry),
        SqlArray array => array.Size,
        SqlLargeValue => SqlLargeValue.RetainedBytes,
        SqlJsonbValue jsonb => 32L + ((24L + jsonb.Text.Length + 7) & ~7L) + ((24L + jsonb.Key.Length + 7) & ~7L),
        // CHAR retains both its padded payload and its trimmed comparison text.
        // Charge both conservatively even when the strings happen to be identical.
        SqlCharacter text => 32L + ((24L + 2L * text.Value.Length + 7) & ~7L)
            + ((24L + 2L * text.Text.Length + 7) & ~7L),
        _ => 32, // conservative boxed scalar charge, independent of value width
    };

    private void Reserve(long bytes)
    {
        _metrics.ReserveHashMemory(bytes, _budget);
        _reserved += bytes;
    }

    public void Dispose()
    {
        if (_state is SqlHashJoinSpill spill) { _state = null; spill.Dispose(); }
        _metrics.ReleaseHashMemory(_reserved);
        _reserved = 0;
        if (_count != 0 && _metrics.DmlMemory(_budget) is { } memory)
        {
            for (int i = 0; i < _count; i++)
            {
                // A cancelled export can have released part of the build.
                if (_entries[i].Row is { } row) { memory.HashRow(row, adding: false); }
            }
        }
        _entries = [];
        _buckets = [];
        _matched = [];
        _count = 0;
    }

    // A suspended probe still owns its key. The file takes over the build,
    // and the probe resumes by ordinal on its next move.
    internal static bool MoveLargest(SqlHashJoinTable?[] builds, int level,
        SqlDatabaseSession owner, SqlJoinPlan plan, CancellationToken token)
    {
        List<SqlHashJoinSpill>? waiting = null;
        while (true)
        {
            int largest = -1;
            for (int i = 0; i < level; i++)
            {
                if (builds[i] is not { IsSpilled: false } held || held._count == 0) { continue; }
                if (largest < 0 || held._reserved > builds[largest]!._reserved) { largest = i; }
            }
            if (largest < 0 && waiting is null) { return false; }
            if (largest >= 0)
            {
                var table = builds[largest]!;
                var spill = new SqlHashJoinSpill(owner, table._keys, table._metrics, table._budget,
                    false, table._state as SqlExpressionEvaluator);
                // The cursor stack owns this file even during a partial export.
                table._state = spill;
                SqlPlanExecutor.ObserveHashSpill?.Invoke("join-move", largest);
                table.ExportSpillPrefix(spill, token, probing: false);
                spill.ClosePrefix(token);
                if (table._metrics.IsAnalyzing) { table._metrics.RecordHashSpillStatus(plan.Steps[largest], true); }
                (waiting ??= []).Add(spill);
                if (!waiting[0].CanStartSorter()) { continue; }
            }
            foreach (var file in waiting!)
            {
                file.StartSorter(token, closed: true);
                file.Seal(token);
            }
            return true;
        }
    }

    internal void Spill(SqlDatabaseSession owner, object?[]? current, CancellationToken token,
        SqlExecutionException? cause = null, long probeBytes = 0)
    {
        if (_state is SqlHashJoinSpill)
        {
            if (cause is not null) { ExceptionDispatchInfo.Throw(cause); }
            throw SqlExecutionException.StatementMemoryBudget(_budget);
        }
        var spill = new SqlHashJoinSpill(owner, _keys, _metrics, _budget, _trackUnmatched, _state as SqlExpressionEvaluator);
        try
        {
            spill.AdoptBuild(this, token, probeBytes);
            _state = spill;
            if (current is not null) { spill.Add(current, token); }
        }
        catch { spill.Dispose(); throw; }
    }

    internal void ExportSpillPrefix(SqlHashJoinSpill spill, CancellationToken token, bool probing)
    {
        var memory = _metrics.DmlMemory(_budget);
        for (int i = 0; i < _count; i++)
        {
            var entry = _entries[i];
            spill.AddHashed(entry.Row, entry.Next != -2, entry.Hash, token);
            _metrics.ReleaseHashMemory(RowBytes(entry.Row));
            _reserved -= RowBytes(entry.Row); _entries[i] = default;
            memory?.HashRow(entry.Row, adding: false);
        }
        memory?.ReleaseSpilledSlots();
        if (probing && _trackUnmatched) { spill.ImportMatches(_matched); }
        if (_entries.Length != 0)
        {
            long arrays = ArrayBytes(_entries.Length);
            _metrics.ReleaseHashMemory(arrays); _reserved -= arrays;
        }
        _entries = []; _buckets = []; _matched = []; _count = 0;
    }
    private record struct Entry(int Hash, int Next, object?[] Row);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlHashJoinTable value)
        {
            _ = value;
        }
    }
}

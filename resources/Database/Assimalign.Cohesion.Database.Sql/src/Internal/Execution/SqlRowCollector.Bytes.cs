using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlRowCollector
{
    // After handoff the file writer owns its scratch. Its arena occupies the
    // remaining grant on the plain ledger.
    internal void ReserveOrder(long bytes)
    {
        if (_memory.Spool is not Spill) { Reserve(bytes); }
    }

    internal void ReleaseOrder(long bytes)
    {
        if (_memory.Spool is not Spill) { Release(bytes); }
    }

    internal static long PrefixAllowance(SqlDatabaseSession owner, SqlStatementMetrics metrics,
        StorageTempStatement? shared = null)
    {
        var engine = owner.Database.Engine;
        var statement = shared ?? SqlHashSpillMetrics.For(metrics)?.JoinStatement;
        long quota = Math.Min(statement?.Quota ?? engine.StatementTempSpaceQuota, engine.TempSpace!.EngineQuota);
        return (quota - (statement?.PhysicalBytes ?? 0)) / 2;
    }

    private bool CanSpill(SqlDatabaseSession? owner, StorageTempStatement? shared, SqlByteOrder order, object?[] pending)
    {
        if (Metrics is null || owner?.Database.Engine.TempSpace is null ||
            order.BorrowsOutput || order.Count < _rows.Count) { return false; }
        // A FULL join defers its merge until the join releases its
        // reservation. Its writer can hand off the byte prefix now.
        var spill = SqlHashSpillMetrics.For(Metrics);
        bool deferred = spill?.FullJoin == true;
        long grant = deferred ? _budget : _budget - (Metrics.HashMemoryBytes - _memory.Bytes);
        if (SqlTempSort.Bound(grant) < 16) { return false; }
        if (deferred || spill?.JoinStatement is { } join && (shared is null || ReferenceEquals(shared, join)))
        { grant -= SpillObjectCharge(_orderBy.Count); }
        int maximum = SqlTempSort.Bound(grant, 2);
        long allowance = PrefixAllowance(owner, Metrics, shared);
        long total = order.KeyBytes + 16L * (_rows.Count + 1L);
        if (total > allowance) { return false; }
        // A file expands every link. Even an ample quota cannot make an
        // individual record fit in the widest two-way merge head.
        for (int i = 0; i < order.Count; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!SqlTempRowCodec.TryGetSpillLength(_rows[order.Row(i)], Metrics, _budget, out int length)
                || 16L + length + order.KeyLength(i) > maximum) { return false; }
            total += length;
            if (total > allowance) { return false; }
        }
        if (!SqlTempRowCodec.TryGetSpillLength(pending, Metrics, _budget, out int size)) { return false; }
        long key = order.PendingWidth();
        return 16L + size + key <= maximum && total + size + key <= allowance;
    }

    private void EnsureSlot()
    {
        int capacity = _rows.Capacity;
        if (_rows.Count < capacity) { return; }
        int next = capacity == 0 ? 4 : checked(capacity * 2);
        Reserve(24 + 8L * next);
        _rows.Capacity = next;
        if (capacity != 0) { Release(24 + 8L * capacity); }
    }

    private object?[]? AddEncoded(SqlByteOrder order, object?[] output, object?[] keys, long ordinal,
        SqlDatabaseSession? owner, StorageTempStatement? shared)
    {
        // A single projected row already owns every key. Keep the key vector
        // available to encode that row when a second one actually arrives.
        if (ReadsOutput && ordinal == 0 && Bound > 0)
        {
            try
            {
                EnsureSlot();
                long charge = _memory.RowBytes(output, out bool wide, 0);
                Reserve(charge);
                if (wide) { _memory.AddRow(output); }
                _rows.Add(output);
                RecordRetainedCount();
                return null;
            }
            catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
            {
                if (CanSpill(owner, shared, order, output) &&
                    TrySpill(new Entry(output, keys, ordinal), owner, shared, failure)) { return output; }
                // The first slot and scratch vector can cost more than one
                // value entry. No key has been encoded or retained yet.
                return ResumeValues(order, output, keys, ordinal, owner, shared);
            }
        }
        bool encoded = false;
        while (true)
        {
            try
            {
                if (order.Count == 0 && _rows.Count == 1)
                {
                    if (!order.Encode(_rows[0], projected: true, budget: _budget))
                    { return ResumeValues(order, output, keys, ordinal, owner, shared); }
                    order.Add();
                }
                bool full = _canBound && _rows.Count >= Bound;
                if (!encoded)
                {
                    bool winner = true;
                    if (!(full ? order.EncodeCandidate(keys, out winner, _budget) : order.Encode(keys, budget: _budget)))
                    { return ResumeValues(order, output, keys, ordinal, owner, shared); }
                    if (!winner) { return output; }
                    encoded = true;
                }
                if (full)
                {
                    int slot = order.Row(0);
                    var replaced = _rows[slot];
                    long difference = _memory.ReplacementBytes(output, [], replaced, [], out bool wide);
                    if (difference > 0) { Reserve(difference); }
                    try { order.Replace(ordinal); }
                    catch { if (difference > 0) { Release(difference); } throw; }
                    if (wide || _memory.HasWideCells) { _memory.Replace(output, [], replaced, []); }
                    if (difference < 0) { Release(-difference); }
                    _rows[slot] = output;
                    return replaced;
                }
                EnsureSlot();
                long bytes = _memory.RowBytes(output, out bool wideRow, 0);
                Reserve(bytes);
                try { order.Add(); }
                catch { Release(bytes); throw; }
                if (wideRow) { _memory.AddRow(output); }
                _rows.Add(output);
                RecordRetainedCount();
                return null;
            }
            catch (SqlExecutionException failure) when (ByteOrder is not null && SqlWindowInputSpool.IsMemoryRefusal(failure))
            {
                if (order.DropReferences()) { continue; }
                bool canSpill = CanSpill(owner, shared, order, output);
                if (ReadsOutput && !order.BorrowsOutput && !canSpill)
                {
                    order.BorrowOutput(_rows);
                    encoded = false;
                    continue;
                }
                if (!canSpill)
                { return ResumeValues(order, output, keys, ordinal, owner, shared); }
                if (TrySpill(new Entry(output, keys, ordinal), owner, shared, failure)) { return output; }
                throw;
            }
        }
    }

    // Never replay a volatile expression. Values of fixed columns are recovered
    // from the comparison bytes, or taken directly from a completed projection.
    private object?[]? ResumeValues(SqlByteOrder order, object?[] output, object?[] keys, long ordinal,
        SqlDatabaseSession? owner, StorageTempStatement? shared)
    {
        var entries = new List<Entry>(_rows.Count);
        for (int i = 0; i < _rows.Count; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int slot = i < order.Count ? order.Row(i) : i;
            entries.Add(new Entry(_rows[slot], order.Values(i, order.HasOutput ? _rows[slot] : null), order.Ordinal(slot)));
        }
        if (order.HasHeap)
        {
            // A later file handoff can occur partway through admission.
            // Restore encounter order so even a split tie remains stable.
            entries.Sort((a, b) =>
            {
                _cancellationToken.ThrowIfCancellationRequested();
                return a.Ordinal.CompareTo(b.Ordinal);
            });
        }
        _rows.Clear();
        _rows.Capacity = 0;
        order.Clear();
        Release(_memory.Bytes);
        _memory.Clear();
        _ordering = new List<Entry>();
        _collations = new Collation[_orderBy.Count];
        ResolveCollations();
        foreach (var entry in entries)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_memory.Spool is Spill spill) { AppendSpilled(spill, entry.Output, entry.Keys); }
            else if (AdmitEntry(entry, owner, shared)) { Ordered.Add(entry); }
        }
        _hasHeap = false;
        _visited = ordinal;
        return Add(output, keys, owner, shared);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlRowCollector
{
    internal const long DeferredWriterBytes = 8704;
    internal const long SpillObjectBytes = 1280;
    internal static long SpillObjectCharge(int columns) => SpillObjectBytes + 48 + 16L * columns + ((columns + 7L) & ~7L);
    internal static long DeferredBufferBytes(int bound) => 24 + ((bound + 7L) & ~7L);
    internal static Action<string>? ObserveSpill { get; set; }
    internal static Action<string, object>? ObserveBuffer { get; set; }
    internal bool HasSpilled => _memory.Spool is Spill or SqlOutputSpool;

    private bool AdmitEntry(Entry entry, SqlDatabaseSession? owner, StorageTempStatement? sharedStatement)
    {
        try { ReserveEntry(entry); return true; }
        catch (SqlExecutionException exception) when (exception.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
        { if (TrySpill(entry, owner, sharedStatement, exception)) { return false; } throw; }
    }

    private bool TrySpill(Entry pending, SqlDatabaseSession? owner, StorageTempStatement? sharedStatement, SqlExecutionException refusal)
    {
        if (owner?.Database.Engine.TempSpace is not { } space || _orderBy.Count == 0) { return false; }
        foreach (var column in _orderBy) { if (!column.Collation.IsFixed) { return false; } }
        bool deferred = SqlHashSpillMetrics.For(Metrics!)?.FullJoin == true;
        var joinStatement = Metrics!.IsStageResult ? SqlHashSpillMetrics.JoinTemp(Metrics, owner) : SqlHashSpillMetrics.For(Metrics)?.JoinStatement;
        var statement = sharedStatement ?? joinStatement;
        bool chargeResidue = deferred || joinStatement is not null && ReferenceEquals(statement, joinStatement);
        System.Diagnostics.Debug.Assert(SqlHashSpillMetrics.For(Metrics!)?.HasOptionalArenas != true);
        long grant = Math.Min(int.MaxValue, deferred ? _budget : _budget - (Metrics!.HashMemoryBytes - _memory.Bytes));
        int bound = SqlTempSort.Bound(grant);
        if (deferred) { bound = Math.Min(SqlTempRowCodec.InitialBufferBytes, bound); }
        if (chargeResidue) { grant -= SpillObjectCharge(_orderBy.Count); }
        if (grant < 65536 || bound < 16)
        {
            // Even when there is no merge arena, distinguish a single row
            // larger than the entire statement budget from a full collector.
            if (SqlTempRowCodec.TryGetLength(pending.Output, out int length) && length > _budget)
            { throw SqlExecutionException.SpillRowBudget(length, _budget); }
            return false;
        }
        var order = ByteOrder;
        var columns = order is null ? new SqlTempSortKeyCodec.Column[_orderBy.Count] : [];
        for (int i = 0; i < columns.Length; i++)
        { columns[i] = new(_orderBy[i].IsDescending, _orderBy[i].NullsFirst, _collations[i]); }
        if (Metrics?.IsInternalResult != true) { SqlSpillLifetime.CheckCapacity(owner); }
        SqlOperatorSpillRefusal.RecordOutputHandoff(Metrics!, refusal);
        var state = new Spill(owner, space, columns, bound, grant, statement);
        try
        {
            // Validate buffered rows as well as the refused row, before comparison or handoff.
            if (order is not null)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    state.Validate(_rows[order.Row(i)], order.KeyLength(i), Metrics!, _budget);
                }
                order.PrepareSpill();
                if (!order.PendingComplete && !order.Encode(pending.Keys)) { throw refusal; }
                state.Validate(pending.Output, order.PendingLength, Metrics!, _budget);
                order.Sort();
                state.PrepareBuffers(deferred);
            }
            else
            {
                foreach (var entry in Ordered) { state.Validate(entry.Output, entry.Keys, Metrics!, _budget); }
                state.Validate(pending.Output, pending.Keys, Metrics!, _budget);
                try { Ordered.Sort(Compare); }
                catch (InvalidOperationException exception) when (exception.InnerException is DatabaseException or OperationCanceledException)
                { ExceptionDispatchInfo.Throw(exception.InnerException); throw; }
            }
            if (deferred)
            {
                // FULL still needs an ordinal merge for unmatched build rows. Keep already
                // evaluated keys/outputs in input order until that producer releases its grant.
                state.Deferred = state.Statement.CreateRun(_cancellationToken);
                state.DeferredBuffer = new byte[state.Bound];
                ObserveSpill?.Invoke("deferred");
                foreach (var encoded in Drain()) { AppendDeferred(state, encoded.Key.Span, encoded.Value.Span); }
                Reserve(DeferredWriterBytes + DeferredBufferBytes(state.Bound));
                _memory.Spool = state; AppendSpilled(state, pending.Output, pending.Keys);
                return true;
            }
            // Scan/join iterators return detached rows after releasing their page latch. Order:
            // SQL object intent locks -> no page latch -> temp run lock -> probe gate -> space gate.
            // No temp call or user callback runs while a storage page latch is held.
            ObserveSpill?.Invoke("handoff");
            state.Sorter = StorageTempSorter.CreateWithSortedPrefix(state.Statement, grant, state.Bound, Drain(), 64, _cancellationToken);
            Reserve(grant); // the arena uses the statement's remaining grant, on the plain ledger
            _memory.Spool = state;
            ObserveSpill?.Invoke("arena");
            AppendSpilled(state, pending.Output, pending.Keys);
            return true;
        }
        catch (StorageTempException exception) { var failure = SqlSpilledResultSet.Translate(exception); RevokeSpill(state, failure); throw failure; }
        catch (AggregateException exception) { var failure = SqlSpilledResultSet.TranslateCleanup(exception); RevokeSpill(state, failure); throw failure; }
        catch (Exception exception) { RevokeSpill(state, exception); throw; }

        IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value)> Drain()
        {
            if (order is not null)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    int slot = order.Row(i);
                    var row = _rows[slot];
                    var key = order.Key(i, state.Prefix);
                    var value = state.Write(row, Metrics!, _budget, measured: true);
                    _rows[slot] = [];
                    Release(_memory.RemoveRow(row, 0));
                    row = [];
                    yield return (key, value);
                }
                _rows.Clear();
                _rows.Capacity = 0;
                state.Prefix = [];
                order.ReleaseRecords();
                Release(_memory.Bytes);
            }
            else
            {
                for (int i = 0; i < Ordered.Count; i++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var entry = Ordered[i];
                    var encoded = state.Encode(entry.Output, entry.Keys, Metrics!, _budget);
                    Ordered[i] = default;
                    long bytes = _memory.RemoveRow(entry.Output) + _memory.RemoveRow(entry.Keys, 0);
                    Release(bytes);
                    entry = default; // the prefix iterator must not root a drained row across its yield
                    yield return encoded;
                }
                Ordered.Clear(); Ordered.Capacity = 0;
            }
            _memory.Clear();
            if (chargeResidue) { Reserve(SpillObjectCharge(_orderBy.Count)); }
            ObserveSpill?.Invoke("drained");
        }
    }

    private void AppendSpilled(Spill state, object?[] output, object?[] keys)
    {
        if (state.Deferred is not null && SqlHashSpillMetrics.For(Metrics!)?.FullJoin != true) { SortDeferred(state); }
        try
        {
            (ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value) encoded;
            if (ByteOrder is { } order)
            {
                if (!order.PendingComplete && !order.Encode(keys)) { throw SqlExecutionException.StatementMemoryBudget(_budget); }
                encoded = (order.Pending, state.Write(output, Metrics!, _budget));
                order.Consumed();
            }
            else { encoded = state.Encode(output, keys, Metrics!, _budget); }
            ObserveSpill?.Invoke("append");
            if (state.Deferred is not null) { AppendDeferred(state, encoded.Key.Span, encoded.Value.Span); }
            else { SqlTempSort.Append(state.Statement, ref state.Sorter!, ref state.Bound, encoded.Key.Span, encoded.Value.Span, _budget, _cancellationToken); }
        }
        catch (StorageTempException exception) { var failure = SqlSpilledResultSet.Translate(exception); RevokeSpill(state, failure); throw failure; }
        catch (AggregateException exception) { var failure = SqlSpilledResultSet.TranslateCleanup(exception); RevokeSpill(state, failure); throw failure; }
        catch (Exception exception) { RevokeSpill(state, exception); throw; }
    }

    private void RevokeSpill(Spill state, Exception failure)
    {
        _memory.Spool = null;
        try { state.Dispose(); }
        catch (SqlExecutionException cleanup) { failure.Data[nameof(SqlRowCollector)] = cleanup; }
        finally
        {
            Metrics?.ReleasePlainSelectMemory(_memory.Bytes);
            _memory.Clear();
            if (ByteOrder is { } order) { order.Clear(); _rows.Clear(); _rows.Capacity = 0; }
            else { Ordered.Clear(); Ordered.Capacity = 0; }
        }
    }

    private void AppendDeferred(Spill state, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        int size = 4 + key.Length + value.Length;
        if (size > state.DeferredBuffer!.Length)
        {
            Reserve(DeferredBufferBytes(size) - DeferredBufferBytes(state.DeferredBuffer.Length));
            state.DeferredBuffer = new byte[size];
        }
        var record = state.DeferredBuffer.AsSpan(0, size);
        BinaryPrimitives.WriteInt32LittleEndian(record, key.Length);
        key.CopyTo(record[4..]); value.CopyTo(record[(4 + key.Length)..]);
        state.Deferred!.Append(record, _cancellationToken);
    }

    private void SortDeferred(Spill state)
    {
        var source = state.Deferred!; source.Seal(_cancellationToken);
        long scratch = hashDeferredReaderBytes + source.MaximumRecordLength;
        System.Diagnostics.Debug.Assert(SqlHashSpillMetrics.For(Metrics!)?.HasOptionalArenas != true);
        long grant = Math.Min(int.MaxValue, _budget - (Metrics!.HashMemoryBytes - _memory.Bytes) - scratch - SpillObjectCharge(_orderBy.Count));
        int bound = SqlTempSort.Admit(grant, SqlTempSort.Bound(grant), source.MaximumRecordLength + 12L, _budget);
        if (grant < 65536 || bound < 16)
        { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        state.DeferredBuffer = null;
        Release(_memory.Bytes); Reserve(SpillObjectCharge(_orderBy.Count));
        Metrics.ReservePlainSelectMemory(scratch, _budget);
        try
        {
            Reserve(grant); state.Grant = grant; state.Bound = bound;
            state.Sorter = StorageTempSorter.Create(state.Statement, grant, bound, 64);
            using var reader = source.OpenReader(StorageTempSpace.PageSize);
            var buffer = new byte[source.MaximumRecordLength];
            while (reader.TryRead(buffer, out int size, _cancellationToken))
            {
                if (size < 4) { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
                int keyLength = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                if (keyLength < 0 || keyLength > size - 4)
                { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
                state.Sorter.Append(buffer.AsSpan(4, keyLength), buffer.AsSpan(4 + keyLength, size - 4 - keyLength), _cancellationToken);
            }
            source.Dispose(); state.Deferred = null; state.DeferredBuffer = null;
        }
        finally { Metrics.ReleasePlainSelectMemory(scratch); }
    }

    private const long hashDeferredReaderBytes = StorageTempSpace.PageSize + 256;

    internal SqlSpilledResultSet TakeSpilled(IReadOnlyList<DatabaseColumn> columns, long offset, long limit)
    {
        if (_memory.Spool is SqlOutputSpool output)
        { return output.Take(columns, _cancellationToken, Math.Max(0, offset - _offset), limit); }
        var state = _memory.Spool as Spill ?? throw new InvalidOperationException();
        try
        {
            if (state.Deferred is not null) { SortDeferred(state); }
            ObserveSpill?.Invoke("complete");
            var reader = state.Sorter!.Complete(_cancellationToken);
            SqlSortSpillMetrics.Record(Metrics!, state.Statement, state.Sorter);
            state.Sorter.Dispose(); state.Sorter = null;
            Release(_memory.Bytes);
            var result = new SqlSpilledResultSet(columns, state.Statement, reader, offset, limit, state.Owner, state.Grant, state.MaximumDecodedRowBytes,
                Metrics!.LargeValueSources, ownsStatement: !ReferenceEquals(state.Statement, SqlHashSpillMetrics.For(Metrics!)?.JoinStatement), stageResult: Metrics.IsStageResult, internalResult: Metrics.IsInternalResult);
            _memory.Spool = null;
            return result;
        }
        catch (StorageTempException exception) { var failure = SqlSpilledResultSet.Translate(exception); RevokeSpill(state, failure); throw failure; }
        catch (AggregateException exception) { var failure = SqlSpilledResultSet.TranslateCleanup(exception); RevokeSpill(state, failure); throw failure; }
        catch (Exception exception) { RevokeSpill(state, exception); throw; }
    }

    [System.Diagnostics.DebuggerDisplay("SQL sort spill")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(Spill.DebugView))]
    internal sealed class Spill : IDisposable
    {
        internal readonly SqlDatabaseSession Owner;
        internal readonly StorageTempStatement Statement;
        internal readonly SqlTempSortKeyCodec.Column[] Columns;
        internal readonly byte[] Families;
        private readonly bool _shared;
        internal int Bound;
        internal long Grant;
        internal long MaximumDecodedRowBytes;
        internal StorageTempSorter? Sorter;
        internal StorageTempRun? Deferred;
        internal byte[]? DeferredBuffer;
        internal Spill(SqlDatabaseSession owner, StorageTempSpace space, SqlTempSortKeyCodec.Column[] columns, int bound, long grant, StorageTempStatement? shared)
        {
            Owner = owner; Grant = grant; Columns = columns; Families = columns.Length == 0 ? [] : new byte[columns.Length]; Bound = bound;
            _shared = shared is not null;
            Statement = shared ?? space.CreateStatement(owner.Database.Engine.StatementTempSpaceQuota);
        }
        internal byte[] Prefix = [];
        private byte[] _row = [];
        private int _prefixWidth;
        private int _rowWidth;

        internal void PrepareBuffers(bool deferred)
        {
            // The first reader needs its merge heads and two decoded rows at
            // once, and DISTINCT ON above it keeps the keys of a third. A
            // compact key can keep an extra run open. Trade fan-in for output
            // space before the sorter chooses its merge groups.
            if (!deferred)
            {
                long head = StorageTempSpace.PageSize + 16L + _prefixWidth + _rowWidth;
                int ways = (int)Math.Clamp((Grant - 3 * MaximumDecodedRowBytes) / head, 2L, 16L);
                Bound = Math.Max(Bound, SqlTempSort.Bound(Grant, ways));
            }
            Prefix = new byte[Math.Max(16, _prefixWidth)];
            _row = new byte[_rowWidth];
        }

        internal void Validate(object?[] output, int keyLength, SqlStatementMetrics metrics, long budget)
        {
            if (!SqlTempRowCodec.TryGetSpillLength(output, metrics, budget, out int length))
            { throw SqlExecutionException.StatementMemoryBudget(budget); }
            Bound = SqlTempSort.Admit(Grant, Bound, 16L + keyLength + length, budget);
            MaximumDecodedRowBytes = Math.Max(MaximumDecodedRowBytes, SqlTempRowCodec.DecodedBytes(output));
            _prefixWidth = Math.Max(_prefixWidth, keyLength);
            _rowWidth = Math.Max(_rowWidth, length);
        }

        internal ReadOnlyMemory<byte> Write(object?[] output, SqlStatementMetrics metrics, long budget, bool measured = false)
        {
            if (!SqlTempRowCodec.TryGetSpillLength(output, metrics, budget, out int length))
            { throw SqlExecutionException.StatementMemoryBudget(budget); }
            if (_row.Length < length) { _row = new byte[length]; }
            if (!SqlTempRowCodec.WriteMeasured(output, metrics, _row.AsSpan(0, length), out int written))
            { throw SqlExecutionException.StatementMemoryBudget(budget); }
            if (!measured) { MaximumDecodedRowBytes = Math.Max(MaximumDecodedRowBytes, SqlTempRowCodec.DecodedBytes(output)); }
            return _row.AsMemory(0, written);
        }

        internal void Validate(object?[] output, object?[] keys, SqlStatementMetrics metrics, long budget)
        {
            if (!SqlTempSortKeyCodec.TryEncode(keys, Columns, Families, out var key)
                || !SqlTempRowCodec.TryGetSpillLength(output, metrics, budget, out int length))
            { throw SqlExecutionException.StatementMemoryBudget(budget); }
            Bound = SqlTempSort.Admit(Grant, Bound, 16L + key.Length + length, budget);
        }
        internal (ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value) Encode(object?[] output, object?[] keys, SqlStatementMetrics metrics, long budget)
        {
            if (!SqlTempSortKeyCodec.TryEncode(keys, Columns, Families, out var key)
                || !SqlTempRowCodec.TryGetSpillLength(output, metrics, budget, out int length))
            { throw SqlExecutionException.StatementMemoryBudget(budget); }
            SqlTempSort.Admit(Grant, Bound, 16L + key.Length + length, budget);
            if (!SqlTempRowCodec.TryEncode(output, metrics, out var value))
            { throw SqlExecutionException.StatementMemoryBudget(budget); }
            MaximumDecodedRowBytes = Math.Max(MaximumDecodedRowBytes, SqlTempRowCodec.DecodedBytes(output));
            return (key, value);
        }
        public void Dispose()
        {
            try
            {
                try { Sorter?.Dispose(); }
                finally
                {
                    try { Deferred?.Dispose(); }
                    finally { if (!_shared) { Statement.Dispose(); } }
                }
            }
            catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
            catch (AggregateException exception) { throw SqlSpilledResultSet.TranslateCleanup(exception); }
        }
        private sealed class DebugView { public DebugView(Spill target) { } }
    }
}

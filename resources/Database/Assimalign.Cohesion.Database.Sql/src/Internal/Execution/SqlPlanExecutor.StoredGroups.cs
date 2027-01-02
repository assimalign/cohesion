using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private sealed partial class StoredScan
    {
        private GroupCache _cache;

        // Stay in synchronous code until a dictionary lookup, an admission
        // decision or a write to a partition needs the enclosing group loop.
        internal bool MoveToMiss(GroupAggregateSlot[]? global, ref long retained,
            ref SqlSelectMemory[]? memory)
        {
            if (global is [{ Accumulator: var single }] && _filters is null)
            {
                var arguments = _group!.Aggregates[0].Arguments;
                if (arguments.Length == 0 && single.Function is SqlCountFunction)
                {
                    while (MoveNext()) { SqlCountFunction.AddRow(single); }
                    return false;
                }
                if (single is SqlSumFunction.Accumulator sum && arguments is [SqlBoundColumn input] &&
                    _reads.Table.Columns[input.Ordinal].Type.Type == DatabaseType.Decimal)
                {
                    while (MoveNext())
                    {
                        try
                        {
                            if (_row.TryReadDecimal(input.Ordinal, out decimal value)) { sum.AddDecimal(value); }
                        }
                        catch (Exception defect) when (defect is DatabaseTypeException or
                            ArgumentException or OverflowException)
                        { _ = Materialize(); throw; }
                    }
                    return false;
                }
            }
            if (global is { Length: > 1 } && _filters is null && AddSharedNumber(global)) { return false; }
            while (MoveNext())
            {
                var states = global ?? FindGroup();
                if (states is null) { return true; }
                Accumulate(states, ref retained, ref memory);
            }
            return false;
        }

        // COUNT, SUM and AVG can share the conversion of one exact input.
        // Inspect all calls before advancing. Keep each count and overflow
        // check in its own accumulator, in the original transition order.
        private bool AddSharedNumber(GroupAggregateSlot[] states)
        {
            int ordinal = -1;
            SqlSumFunction.Accumulator? exact = null;
            SqlAggregateAccumulator? rows = null;
            for (int i = 0; i < states.Length; i++)
            {
                var state = states[i].Accumulator;
                if (state is SqlSumFunction.Accumulator total) { exact = total; }
                else if (state.Function is not SqlCountFunction) { return false; }
                var arguments = _group!.Aggregates[i].Arguments;
                if (arguments.Length == 0)
                {
                    if (rows is not null) { return false; }
                    rows = state;
                    continue;
                }
                int column = ((SqlBoundColumn)arguments[0]).Ordinal;
                if (ordinal >= 0 && column != ordinal) { return false; }
                ordinal = column;
            }
            if (exact is null) { return false; }

            while (MoveNext())
            {
                SqlValue value;
                try { value = _row.Read(ordinal); }
                catch (Exception defect) when (defect is DatabaseTypeException or ArgumentException or OverflowException)
                { _ = Materialize(); throw; }
                if (value.IsNull)
                {
                    if (rows is not null) { SqlCountFunction.AddRow(rows); }
                    continue;
                }
                decimal number = exact.Number(value);
                foreach (var slot in states)
                {
                    var state = slot.Accumulator;
                    if (state is SqlSumFunction.Accumulator sum) { sum.AddDecimal(number); }
                    else { SqlCountFunction.AddRow(state); }
                }
            }
            return true;
        }

        // Only the ordinary dictionary can create a group. Remember the answer
        // after admission (including a collation-equivalent spelling on a miss).
        private GroupAggregateSlot[]? FindGroup()
        {
            try { return _cache.Find(ref _row, _group!.Keys); }
            catch (Exception defect) when (defect is DatabaseTypeException or ArgumentException or OverflowException)
            { _ = Materialize(); throw; }
        }

        internal object?[] ReadKey()
        {
            var keys = _group!.Keys;
            var key = new object?[keys.Count];
            try
            {
                for (int i = 0; i < key.Length; i++)
                { key[i] = _row.Read(((SqlBoundColumn)keys[i].Value).Ordinal).ToObject(); }
            }
            catch (Exception defect) when (defect is DatabaseTypeException or ArgumentException or OverflowException)
            { _ = Materialize(); throw; }
            return key;
        }

        internal void Accumulate(GroupAggregateSlot[] states, ref long retained,
            ref SqlSelectMemory[]? memory)
        {
            _cache.Remember(states);
            var calls = _group!.Aggregates;
            var array = calls as SqlGroupAggregate[];
            int previous = -1;
            SqlValue value = default;
            try
            {
                for (int i = 0; i < states.Length; i++)
                {
                    if (_filters?[i] is { } filter && !filter.Matches(ref _row, _evaluator)) { continue; }
                    var state = states[i].Accumulator;
                    var call = array is null ? calls[i] : array[i];
                    if (call.Function is SqlCountFunction)
                    {
                        if (call.Arguments.Length == 0 || !_row.IsNull(((SqlBoundColumn)call.Arguments[0]).Ordinal))
                        { SqlCountFunction.AddRow(state); }
                        continue;
                    }

                    int ordinal = ((SqlBoundColumn)call.Arguments[0]).Ordinal;
                    var extreme = state as SqlExtremumFunction.Accumulator;
                    if (previous != ordinal)
                    {
                        if (extreme is { CanCompareBytes: true } && _row.TryBytes(ordinal, out var bytes) &&
                            !extreme.ReplacesBytes(bytes))
                        {
                            extreme.CountInput();
                            continue;
                        }
                        value = _row.Read(ordinal);
                        previous = ordinal;
                    }
                    if (value.IsNull) { continue; }
                    if (extreme is null) { SqlSumFunction.AddStored(state, value); }
                    else if (value.Type is (DatabaseType.String or DatabaseType.Character or
                        DatabaseType.Binary or DatabaseType.JsonBinary) && _owner.ChargesSelectBuffers)
                    {
                        long credit = AdmitNativeAggregateState(state, new ReadOnlySpan<SqlValue>(in value),
                            ref retained, _metrics, _owner._definitions.StatementMemoryBudget, ref memory, calls, i);
                        extreme.AddStored(value);
                        if (credit != 0) { _metrics.ReleasePlainSelectMemory(credit); retained -= credit; }
                    }
                    else { extreme.AddStored(value); }
                }
            }
            catch (Exception defect) when (defect is DatabaseTypeException or ArgumentException or
                OverflowException or SqlEvaluationException)
            { _ = Materialize(); throw; }
        }
    }

    // A direct map, local to one invocation. A tag and payload fit in one
    // machine word for the common integer keys. Longer tuples share a bounded
    // byte area. Refuse keys that do not fit instead of keeping row references.
    [DebuggerDisplay("Stored groups ({_probes} probes)")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private struct GroupCache : IDisposable
    {
        private const int small = 32;
        private const int large = 8192;
        private const int tupleCount = 2048;
        private const int tupleBytes = 32;

        [DebuggerDisplay("Group bucket {Key}")]
        [DebuggerTypeProxy(typeof(DebugView))]
        private struct Bucket
        {
            internal ulong Key;
            internal GroupAggregateSlot[]? Group;

            private sealed class DebugView
            {
                public DebugView(Bucket bucket) { _ = bucket; }
            }
        }

        private Bucket[]? _buckets;
        private byte[]? _tuples;
        private int _probes;
        private int _misses;
        private int _write;
        private ulong _key;
        private ulong _last;
        private int _runs;

        internal GroupAggregateSlot[]? Find(ref SqlRowCodec.StoredRow row, IReadOnlyList<SqlBoundKey> keys)
        {
            if (_probes < 0) { return null; }
            if (keys.Count != 1) { return FindTuple(ref row, keys); }
            int ordinal = ((SqlBoundColumn)keys[0].Value).Ordinal;
            var part = row.Component(ordinal);
            if (part.Length > 8 || _tuples is not null ||
                !part.IsEmpty && (DatabaseType)part[0] is DatabaseType.String or DatabaseType.Binary)
            { return FindTuple(ref row, keys); }
            // A missing tail and NULL may have different values.
            if (part.IsEmpty && !row.IsNull(ordinal)) { return FindTuple(ref row, keys); }
            ulong key = part.Length switch
            {
                0 => 0,
                2 => BinaryPrimitives.ReadUInt16BigEndian(part),
                3 => ((ulong)part[0] << 16) | BinaryPrimitives.ReadUInt16BigEndian(part[1..]),
                5 => ((ulong)part[0] << 32) | BinaryPrimitives.ReadUInt32BigEndian(part[1..]),
                _ => Pack(part),
            };
            if (_buckets is null) { Rent(small); }
            // Adjacent repeats need only the previous key. Count runs as well
            // as probes so four consecutive rows per distinct key do not mask
            // a long stream with no reuse beyond the current run.
            if (key != _last) { _runs++; _last = key; }
            _probes++;
            // The pool may return a longer array than the one asked for.
            int size = _buckets!.Length < large ? small : large;
            int slot = (int)key & (size - 1);
            ref var bucket = ref _buckets[slot];
            if (bucket.Key == key && bucket.Group is { } hit) { _write = -1; return hit; }

            _misses++;
            if (size == small && _misses > small)
            {
                Release();
                Rent(large);
                slot = (int)key & (large - 1);
            }
            if (_misses >= large * 2 && _misses * 4L >= _runs * 3L)
            { Disable(); return null; }
            _key = key;
            _write = slot;
            return null;
        }

        private static ulong Pack(ReadOnlySpan<byte> part)
        {
            ulong key = 0;
            foreach (byte value in part) { key = (key << 8) | value; }
            return key;
        }

        private GroupAggregateSlot[]? FindTuple(ref SqlRowCodec.StoredRow row, IReadOnlyList<SqlBoundKey> keys)
        {
            // A length before each component distinguishes boundaries, a
            // missing value and NULL. A missing non-null tail has its own marker.
            _write = -1;
            if (_tuples is null)
            {
                Release();
                Rent(tupleCount);
                _tuples = ArrayPool<byte>.Shared.Rent(tupleCount * tupleBytes);
            }
            Span<byte> tuple = stackalloc byte[tupleBytes];
            int length = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                int ordinal = ((SqlBoundColumn)keys[i].Value).Ordinal;
                var part = row.Component(ordinal);
                if (part.Length >= tupleBytes - length)
                { Disable(); return null; }
                tuple[length++] = part.IsEmpty && !row.IsNull(ordinal) ? byte.MaxValue : (byte)part.Length;
                part.CopyTo(tuple[length..]);
                length += part.Length;
            }
            tuple = tuple[..length];
            var hash = new HashCode();
            hash.AddBytes(tuple);
            ulong fingerprint = (uint)hash.ToHashCode() | ((ulong)length << 32);
            if (fingerprint != _last) { _runs++; _last = fingerprint; }
            _probes++;
            int home = (int)fingerprint & (tupleCount - 1);
            int slot = home;
            for (int step = 0; step < 15; step++)
            {
                ref var candidate = ref _buckets![slot];
                if (candidate.Group is null) { break; }
                if (candidate.Key == fingerprint &&
                    tuple.SequenceEqual(_tuples.AsSpan(slot * tupleBytes, length))) { return candidate.Group; }
                slot = (slot + 1) & (tupleCount - 1);
            }
            _misses++;
            if (_misses >= tupleCount * 2 && _misses * 4L >= _runs * 3L)
            { Disable(); return null; }
            ref var bucket = ref _buckets![slot];
            var saved = _tuples.AsSpan(slot * tupleBytes, length);
            // Invalidate before the dictionary lookup. A spilled miss never
            // installs its state, nor can it alias the evicted entry.
            bucket = default;
            tuple.CopyTo(saved);
            _key = fingerprint;
            _write = slot;
            return null;
        }

        internal void Remember(GroupAggregateSlot[] group)
        {
            if (_write < 0 || _buckets is null) { return; }
            _buckets[_write] = new Bucket { Key = _key, Group = group };
        }

        private void Rent(int count)
        {
            _buckets = ArrayPool<Bucket>.Shared.Rent(count);
            Array.Clear(_buckets);
        }

        private void Release()
        {
            if (_buckets is not null) { ArrayPool<Bucket>.Shared.Return(_buckets, clearArray: true); }
            _buckets = null;
        }

        private void Disable()
        {
            Dispose();
            _probes = -1;
            StoredReadObserver.Value?.Invoke("group cache disabled");
        }

        public void Dispose()
        {
            Release();
            if (_tuples is not null) { ArrayPool<byte>.Shared.Return(_tuples); }
            _tuples = null;
        }

        private sealed class DebugView
        {
            public DebugView(GroupCache cache) { _ = cache; }
        }
    }
}

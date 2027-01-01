using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlByteOrder
{
    private const int blockSize = 2048;
    private readonly IReadOnlyList<SqlBoundOrdering>? _columns;
    // A borrowed projection has given its segments back.
    private object? _backing;
    private List<object?[]>? Outputs => _backing as List<object?[]>;
    private Segments? Sharing => _backing as Segments;
    internal long KeyBytes { get; private set; }
    internal object?[] Keys => _keyVector as object?[] ?? [];
    private Record[][]? _blocks;
    private int _block;
    private int _start;
    private int _count;
    private long[]? _ordinals;

    internal SqlByteOrder(IReadOnlyList<SqlBoundOrdering> columns, Action<long> reserve, Action<long> release,
        CancellationToken token)
    {
        _columns = columns;
        _owner = reserve;
        _release = release;
        _token = token;
        reserve(BufferBytes(32) + Slots(columns.Count));
        _keyVector = new object?[columns.Count];
        _scratch = new byte[32];
    }

    internal SqlByteOrder(IReadOnlyList<SqlBoundOrdering> columns, SqlRowCollector collector, CancellationToken token)
    {
        _owner = collector;
        _columns = columns;
        _token = token;
        Reserve(BufferBytes(16) + Slots(columns.Count));
        _keyVector = new object?[columns.Count];
        _scratch = new byte[16];
    }

    private void Reserve(long bytes)
    {
        if (Sharing is null) { Charge(bytes); return; }
        try { Charge(bytes); }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
        {
            DropReferences();
            Charge(bytes);
        }
    }

    private bool TryReserve(long bytes)
    {
        try { Reserve(bytes); return true; }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure)) { return false; }
    }

    private void Charge(long bytes)
    {
        if (_owner is SqlRowCollector collector) { collector.ReserveOrder(bytes); }
        else { ((Action<long>)_owner)(bytes); }
    }

    private void Return(long bytes)
    {
        if (_owner is SqlRowCollector collector) { collector.ReleaseOrder(bytes); }
        else { _release!(bytes); }
    }

    internal static bool CanEncode(IReadOnlyList<SqlBoundOrdering> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (!column.Collation.IsFixed || column.ApplicationValue || column.Type is DatabaseType.Null or DatabaseType.Vector
                or DatabaseType.Geometry or DatabaseType.Geography) { return false; }
        }
        return columns.Count != 0;
    }

    internal int Count => _count;
    internal bool ReadsOutput { get; init; }
    // The rows beside the keys are completed projections.
    internal bool HasOutput { get; init; }
    internal ReadOnlyMemory<byte> Pending
    {
        get
        {
            ExpandPending();
            return _scratch.AsMemory(0, _length);
        }
    }

    internal int PendingLength => _length;

    internal long PendingWidth()
    {
        if (PendingComplete) { return _length; }
        // When scratch growth failed mid-key, only the values are complete.
        long width = 0;
        foreach (object? value in Keys) { width += 2 * SqlHashJoinTable.ValueBytes(value); }
        return width;
    }
    internal bool HasHeap => _ordinals is not null;
    internal long Ordinal(int row) => row < 0 ? long.MaxValue : _ordinals is null ? row : _ordinals[row];

    internal bool PendingComplete { get; private set; }
    private bool _spilling;
    internal void PrepareSpill()
    {
        if (PendingComplete) { ExpandPending(); }
        _spilling = true;
    }
    internal void Consumed() => PendingComplete = false;

    internal bool Encode(object?[] keys, bool projected = false, long budget = 0)
    {
        PendingComplete = false;
        _length = 0;
        if (Outputs is not null) { return true; }
        if (_backing is not null || _garbage != 0) { StartKey(); }
        var columns = _columns!;
        for (int i = 0; i < _keyVector.Length; i++)
        {
            var key = columns[i];
            object? value = projected ? SqlLargeValue.Read(keys[key.OutputIndex]) : keys[i];
            if (key.Type == DatabaseType.Int32 && value is int number && _scratch.Length - _length >= 5)
            {
                int mask = key.IsDescending ? -1 : 0;
                _scratch[_length++] = (byte)(Sign(number) ^ mask);
                if (number != 0)
                {
                    BinaryPrimitives.WriteInt32BigEndian(_scratch.AsSpan(_length), number ^ int.MinValue ^ mask);
                    _length += 4;
                }
            }
            else
            {
                int start = _length;
                if (EncodeColumn(i, key.Type, value, key, budget)) { continue; }
                // A function can return a different numeric width. This can
                // first happen after the prefix is already on disk.
                if (ExactNumber(value, key.Type) is not { } numberOfType) { return false; }
                _length = start;
                if (!Component(i, key.Type, numberOfType, key, element: false)) { return false; }
            }
        }
        PendingComplete = true;
        return true;
    }

    // Conversion alone could round a fractional key or merge adjacent BIGINTs.
    // Only an equivalent value can use the column's existing representation.
    private static object? ExactNumber(object? value, DatabaseType type)
    {
        if (value is not (sbyte or short or int or long or float or double or decimal)) { return null; }
        try
        {
            object? converted = type switch
            {
                DatabaseType.Int8 => Convert.ToSByte(value, CultureInfo.InvariantCulture),
                DatabaseType.Int16 => Convert.ToInt16(value, CultureInfo.InvariantCulture),
                DatabaseType.Int32 => Convert.ToInt32(value, CultureInfo.InvariantCulture),
                DatabaseType.Int64 => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                DatabaseType.Float32 => Convert.ToSingle(value, CultureInfo.InvariantCulture),
                DatabaseType.Float64 => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                DatabaseType.Decimal => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                _ => null,
            };
            return converted is not null && SqlValueComparer.Compare(value, converted) == 0 ? converted : null;
        }
        catch (OverflowException) { return null; }
    }

    // The last block is also the fast path for appending. Earlier starts are
    // 0, 3, 8, 16, ..., 2048, 4096, ... so random access takes no search.
    private ref Record At(int index)
    {
        if (index >= _start) { return ref _records[index - _start]; }
        if (index < 3) { return ref _blocks![0][index]; }
        if (index < 8) { return ref _blocks![1][index - 3]; }
        if (index >= blockSize) { return ref _blocks![9 + index / blockSize][index % blockSize]; }
        int power = BitOperations.Log2((uint)index);
        return ref _blocks![power - 1][index - (1 << power)];
    }

    internal int Row(int at) => At(at).Row;

    private static long RecordBytes(int length) => length == 0 ? 0 : 24L + 24L * length;
    private static long Slots(int length) => length == 0 ? 0 : 24L + 8L * length;

    private void AddBlock()
    {
        if (_records.Length != 0 && (_blocks is null || _block == _blocks.Length))
        {
            int capacity = _blocks is null ? 4 : checked(_blocks.Length * 2);
            Reserve(Slots(capacity));
            var next = new Record[capacity][];
            if (_blocks is not null)
            {
                _blocks.CopyTo(next, 0);
                Return(Slots(_blocks.Length));
            }
            _blocks = next;
        }
        int length = _count switch { 0 => 3, 3 => 5, _ => Math.Min(_count, blockSize) };
        Reserve(RecordBytes(length));
        if (_records.Length != 0) { _blocks![_block++] = _records; }
        _start = _count;
        _records = new Record[length];
    }

    internal void Add()
    {
        if (_count == _start + _records.Length) { AddBlock(); }
        var record = Save(_count);
        KeyBytes += _length;
        if (_ordered && _count > 0 && Compare(At(_count - 1), record) > 0) { _ordered = false; }
        _records[_count - _start] = record;
        _count++;
    }

    private bool Consolidate()
    {
        // A full grant must still be able to produce a sorted spill prefix.
        if (!TryReserve(RecordBytes(_count))) { return false; }
        var records = new Record[_count];
        int offset = 0;
        for (int i = 0; i <= _block; i++)
        {
            var source = i == _block ? _records : _blocks![i];
            int count = Math.Min(source.Length, _count - offset);
            for (int start = 0; start < count; start += 1024)
            {
                _token.ThrowIfCancellationRequested();
                source.AsSpan(start, Math.Min(count - start, 1024)).CopyTo(records.AsSpan(offset + start));
            }
            offset += count;
            if (i == _block) { _records = []; }
            else { _blocks![i] = []; }
            Return(RecordBytes(source.Length));
        }
        Return(Slots(_blocks!.Length));
        _blocks = null;
        _block = _start = 0;
        _records = records;
        return true;
    }

    // A refused consolidation still has random access to every record.
    private void SortBlocks()
    {
        Heapify();
        for (int end = _count - 1; end > 0; end--)
        {
            _token.ThrowIfCancellationRequested();
            Record last = At(end);
            At(end) = At(0);
            SiftDown(0, last, end);
        }
    }

    private int Stable(Record left, Record right)
    {
        int result = Compare(left, right);
        return result != 0 ? result : Ordinal(left.Row).CompareTo(Ordinal(right.Row));
    }

    private void SiftDown(int parent, Record value, int count, int slot = -1)
    {
        while (parent < count / 2)
        {
            int child = 2 * parent + 1;
            if (child + 1 < count && Stable(At(child), At(child + 1)) < 0) { child++; }
            if (Stable(value, At(child)) >= 0) { break; }
            At(parent) = At(child);
            parent = child;
        }
        At(parent) = slot < 0 ? value : value with { Row = slot };
    }

    private void Heapify()
    {
        for (int i = _count / 2 - 1; i >= 0; i--)
        {
            _token.ThrowIfCancellationRequested();
            SiftDown(i, At(i), _count);
        }
        _ordered = false;
    }

    private void EnsureHeap()
    {
        if (_ordinals is null)
        {
            Reserve(Slots(_count));
            _ordinals = new long[_count];
            for (int i = 0; i < _count; i++) { _token.ThrowIfCancellationRequested(); _ordinals[i] = i; }
            if (_blocks is not null) { Consolidate(); }
            Heapify();
        }
    }

    internal void Replace(long ordinal)
    {
        var root = At(0);
        var replacement = Save(Outputs is null ? root.Row : -1);
        if (Outputs is null)
        {
            KeyBytes += _length - KeyLength(0);
            if (root.Tail >= 0) { Discard(root.Tail); }
        }
        _ordinals![root.Row] = ordinal;
        SiftDown(0, replacement, _count, root.Row);
    }

    private void Compact()
    {
        int size = _stored - _garbage;
        Reserve(BufferBytes(size));
        var next = size == 0 ? Array.Empty<byte>() : new byte[size];
        int offset = 0;
        for (int i = 0; i < _count; i++)
        {
            _token.ThrowIfCancellationRequested();
            ref var record = ref At(i);
            if (record.Tail < 0) { continue; }
            record = record with { Tail = CopyLive(record.Tail, next, ref offset) };
        }
        System.Diagnostics.Debug.Assert(offset == size);
        if (Sharing is { } segments) { FixTable(segments, next); }
        long previous = ReleaseTails();
        _tails = next;
        _used = _end = _stored = size;
        _numbers = (int)((size + tailBlockBytes - 1L) >> tailBlockBits);
        Return(previous);
    }

    internal int KeyLength(int at)
    {
        int offset = At(at).Tail;
        if (offset < 0) { return ~offset; }
        int length = Get(offset);
        return 16 + (length < 0 ? ~length : length);
    }

    // The receiver consumes this memory before requesting another record.
    internal ReadOnlyMemory<byte> Key(int at, byte[]? destination = null)
    {
        var record = At(at);
        int length = KeyLength(at);
        var buffer = destination ?? _scratch;
        BinaryPrimitives.WriteUInt64BigEndian(buffer, record.High);
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(8), record.Low);
        if (length > 16) { CopyTail(record.Tail, buffer.AsSpan(16)); }
        return buffer.AsMemory(0, length);
    }

    internal void SortAndPermute(List<object?[]> rows)
    {
        // The final in-memory permutation has no file or partition consumer.
        // If every key starts with the same sixteen bytes, move a short
        // distinguishing suffix into the record once, before the sort.
        if (!_ordered && _backing is null && _count > 1 && At(0).Tail >= 0)
        { AbbreviateCommonPrefix(); }
        Sort();
        Permute(rows);
    }

    private void AbbreviateCommonPrefix()
    {
        var first = At(0);
        var prefix = Tail(first.Tail);
        int longest = prefix.Length;
        for (int i = 1; i < _count; i++)
        {
            _token.ThrowIfCancellationRequested();
            var record = At(i);
            if (first.High != record.High || first.Low != record.Low || record.Tail < 0) { return; }
            var tail = Tail(record.Tail);
            longest = Math.Max(longest, tail.Length);
            prefix = prefix[..prefix.CommonPrefixLength(tail)];
            if (longest - prefix.Length > 16) { return; }
        }
        for (int i = 0; i < _count; i++)
        {
            _token.ThrowIfCancellationRequested();
            ref var record = ref At(i);
            var suffix = Tail(record.Tail)[prefix.Length..];
            suffix.CopyTo(_scratch);
            _length = suffix.Length;
            record = PrefixRecord(record.Row);
        }
    }

    internal void Permute(List<object?[]> rows)
    {
        if (_ordered) { return; }
        var values = CollectionsMarshal.AsSpan(rows);
        for (int i = 0; i < _count; i++)
        {
            _token.ThrowIfCancellationRequested();
            if (Row(i) == i) { continue; }
            var first = values[i];
            int at = i;
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                ref var record = ref At(at);
                int from = record.Row;
                record = record with { Row = at };
                if (from == i) { break; }
                values[at] = values[from];
                at = from;
            }
            values[at] = first;
        }
    }

    internal void Clear()
    {
        ReleaseRecords();
        _keyVector = Array.Empty<object?>();
        _scratch = [];
        _elements = null;
        _enumNames = null;
        _backing = null;
    }

    internal bool BorrowsOutput => Outputs is not null;

    internal void BorrowOutput(List<object?[]> rows)
    {
        ReleaseSegments();
        _backing = rows;
        _ordered = false;
        long bytes = ReleaseTails() + BufferBytes(_scratch.Length);
        _scratch = [];
        Return(bytes);
    }

    // Keep a comparable prefix without growing scratch for an arbitrarily
    // long output value. If a rune, escape or component boundary needs the
    // general encoder, compare that row directly against its peers.
    private Record BorrowedRecord(int row)
    {
        var column = _columns![0];
        var value = row >= 0 && row < Outputs!.Count ? SqlLargeValue.Read(Outputs[row][column.OutputIndex]) : Keys[0];
        var unknown = new Record(0, 0, row, int.MinValue);
        if (value is not string { Length: >= 16 } text) { return unknown; }
        Span<byte> prefix = stackalloc byte[16];
        bool fold = column.Collation.Resolve(null) != Collation.Binary;
        int mask = column.IsDescending ? 255 : 0;
        for (int i = 0; i < prefix.Length; i++)
        {
            int c = text[i];
            if ((uint)(c - 1) >= 127) { return unknown; }
            if (fold) { c = CollationUnicodeData.FoldAscii(c); }
            prefix[i] = (byte)((i == 0 ? c + 2 : c) ^ mask);
        }
        return new Record(BinaryPrimitives.ReadUInt64BigEndian(prefix),
            BinaryPrimitives.ReadUInt64BigEndian(prefix[8..]), row, -1);
    }

    private int CompareOutputs(int left, int right)
    {
        for (int i = 0; i < _columns!.Count; i++)
        {
            var key = _columns[i];
            var a = left < 0 ? Keys[i] : SqlLargeValue.Read(Outputs![left][key.OutputIndex]);
            var b = right < 0 ? Keys[i] : SqlLargeValue.Read(Outputs![right][key.OutputIndex]);
            if (ReferenceEquals(a, b)) { continue; }
            int comparison = SqlPlanExecutor.CompareOrderingValues(a, b, key.IsDescending ? -1 : 1,
                key.NullsFirst ? -1 : 1, key.Collation.Resolve(null));
            if (comparison != 0) { return comparison; }
        }
        return 0;
    }

    internal void ReleaseRecords()
    {
        if (PendingComplete) { ExpandPending(); }
        ReleaseSegments();
        long bytes = RecordBytes(_records.Length) + ReleaseTails() + Slots(_ordinals?.Length ?? 0);
        if (_blocks is not null)
        {
            bytes += Slots(_blocks.Length);
            for (int i = 0; i < _block; i++) { bytes += RecordBytes(_blocks[i].Length); }
        }
        _records = [];
        _blocks = null;
        _ordinals = null;
        KeyBytes = 0;
        _count = _block = _start = 0;
        Return(bytes);
    }
}

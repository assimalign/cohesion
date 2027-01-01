using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The places of rows in the order they were added. A place is the distance to the one before it,
// one to ten bytes long, and each block starts again at zero. The first blocks stay in memory and
// count against the statement. A clustered block also keeps the encoded keys.
// The later ones go to a temporary run when the engine has temporary files.
[DebuggerDisplay("Row places: {Count}")]
[DebuggerTypeProxy(typeof(SqlRowPlaces.DebugView))]
internal sealed class SqlRowPlaces : IDisposable
{
    private const int maximumBlockBytes = 8 * 1024;
    private const int minimumBlockBytes = 64;
    private const int maximumPlaceBytes = 10;
    // A statement can keep two lists, and it needs memory for its rows as well.
    private const int budgetShare = 4;

    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly SqlDatabaseSession? _owner;
    private readonly List<(byte[] Bytes, int Length)> _blocks = [];
    private readonly int _blockBytes;
    private byte[] _block;
    private int _length;
    private ulong _last;
    private long _reserved;
    private StorageTempRun? _run;

    /// <param name="metrics">The statement that pays for the blocks in memory.</param>
    /// <param name="budget">The statement's memory budget.</param>
    /// <param name="owner">The session whose engine has temporary files, or null.</param>
    internal SqlRowPlaces(SqlStatementMetrics metrics, long budget, SqlDatabaseSession? owner, bool clustered = false)
    {
        _metrics = metrics;
        _budget = budget;
        _owner = owner;
        _blockBytes = (int)Math.Clamp(budget / 16, minimumBlockBytes, maximumBlockBytes);
        if (clustered) { _blockBytes = Math.Max(_blockBytes, maximumPlaceBytes + sizeof(ushort) + BTreeIndex.MaxKeyLength); }
        _block = new byte[_blockBytes];
        // With temporary files the open block is working memory, as the buffer of a run is.
        _ = TryReserve();
    }

    internal long Count { get; private set; }

    internal bool IsSpilled => _run is not null;

    internal void AddPrepared(SqlCatalogTable table, SqlRowId place, byte[] image, CancellationToken token)
        => Add(place, token, table.ClusteredIndex is null ? default : SqlRowVersions.ClusteringKey(image).Encoded.Span);

    internal void Add(SqlRowId place, CancellationToken cancellationToken, ReadOnlySpan<byte> key = default)
    {
        if (_length != 0 && _blockBytes - _length < maximumPlaceBytes + (key.IsEmpty ? 0 : 1 + sizeof(ushort) + key.Length))
        { CompleteBlock(cancellationToken); }
        long distance = unchecked((long)(place.Number - _last));
        ulong code = unchecked((ulong)((distance << 1) ^ (distance >> 63)));
        if (!key.IsEmpty && _length != 0)
        {
            // A tag below 128 holds a four-bit zigzag distance and a three-bit
            // suffix length. Every suffix is relative to the first key in this
            // block, so neither the writer nor the reader needs a key history.
            var first = FirstKey(_block);
            if (code < 16 && first.Length == key.Length)
            {
                int suffix = key.Length - first.CommonPrefixLength(key);
                if (suffix < 8)
                {
                    _block[_length++] = (byte)(((int)code << 3) | suffix);
                    key[^suffix..].CopyTo(_block.AsSpan(_length));
                    _length += suffix;
                    _last = place.Number;
                    Count++;
                    return;
                }
            }
            _block[_length++] = byte.MaxValue; // full distance and key
        }
        while (code >= 0x80)
        {
            _block[_length++] = (byte)(code | 0x80);
            code >>= 7;
        }
        _block[_length++] = (byte)code;
        if (!key.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_block.AsSpan(_length), checked((ushort)key.Length));
            _length += sizeof(ushort);
            key.CopyTo(_block.AsSpan(_length));
            _length += key.Length;
        }
        _last = place.Number;
        Count++;
    }

    private static ReadOnlySpan<byte> FirstKey(ReadOnlySpan<byte> block)
    {
        int start = 0;
        while (block[start++] >= 0x80) { }
        int length = BinaryPrimitives.ReadUInt16LittleEndian(block[start..]);
        return block.Slice(start + sizeof(ushort), length);
    }

    // The places can be read any number of times once the last one was added.
    internal void Complete(CancellationToken cancellationToken)
    {
        try { _run?.Seal(cancellationToken); }
        catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
    }

    internal Reader Read() => new(this);

    public void Dispose()
    {
        _metrics.ReleasePlainSelectMemory(_reserved);
        _reserved = 0;
        _blocks.Clear();
        var run = _run;
        _run = null;
        try { run?.Dispose(); }
        catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
        catch (AggregateException failure) { throw SqlSpilledResultSet.TranslateCleanup(failure); }
    }

    private void CompleteBlock(CancellationToken cancellationToken)
    {
        if (_run is null && TryReserve())
        {
            _blocks.Add((_block, _length));
            _block = new byte[_blockBytes];
        }
        else
        {
            try
            {
                _run ??= SqlHashSpillMetrics.JoinTemp(_metrics, _owner!, reportJoin: false).CreateRun(cancellationToken);
                _run.Append(_block.AsSpan(0, _length), cancellationToken);
            }
            catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
        }
        _length = 0;
        _last = 0;
    }

    // Memory for one more block. Without temporary files the refusal is the statement's.
    private bool TryReserve()
    {
        if (_owner is not null && (_reserved + _blockBytes > _budget / budgetShare || _blockBytes > _budget - _metrics.HashMemoryBytes))
        {
            return false;
        }
        _metrics.ReservePlainSelectMemory(_blockBytes, _budget);
        _reserved += _blockBytes;
        return true;
    }

    /// <summary>
    /// Reads the places in the order they were added.
    /// </summary>
    [DebuggerDisplay("Row places reader")]
    [DebuggerTypeProxy(typeof(SqlRowPlaces.Reader.DebugView))]
    internal sealed class Reader : IDisposable
    {
        private readonly SqlRowPlaces _places;
        private StorageTempRunReader? _run;
        private byte[] _bytes = [];
        private int _length;
        private int _position;
        private int _next;
        private ulong _last;

        internal Reader(SqlRowPlaces places)
        {
            _places = places;
        }

        // A sorted part can span multiple reads of the same temporary buffer.
        internal bool TryReadClustered(out SqlRowId place, out byte[] key, CancellationToken cancellationToken)
        {
            if (_position == _length && !TryReadBlock(cancellationToken))
            {
                place = default;
                key = [];
                return false;
            }
            byte tag = _position == 0 ? byte.MaxValue : _bytes[_position++];
            if (tag != byte.MaxValue)
            {
                key = FirstKey(_bytes).ToArray();
                int suffix = tag & 7;
                _bytes.AsSpan(_position, suffix).CopyTo(key.AsSpan(key.Length - suffix));
                _position += suffix;
                place = Decode((uint)tag >> 3);
                return true;
            }
            TryRead(out place, cancellationToken);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(_bytes.AsSpan(_position));
            _position += sizeof(ushort) + length;
            key = _bytes.AsSpan(_position - length, length).ToArray();
            return true;
        }

        internal bool TryRead(out SqlRowId place, CancellationToken cancellationToken)
        {
            if (_position == _length && !TryReadBlock(cancellationToken))
            {
                place = default;
                return false;
            }
            ulong code = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte part = _bytes[_position++];
                code |= (ulong)(part & 0x7F) << shift;
                if (part < 0x80) { break; }
            }
            place = Decode(code);
            return true;
        }

        private SqlRowId Decode(ulong code)
        {
            _last = unchecked(_last + (ulong)((long)(code >> 1) ^ -(long)(code & 1)));
            return new SqlRowId(_last);
        }

        public void Dispose()
        {
            _run?.Dispose();
        }

        // The blocks in memory come first, then those of the run, then the one that was not full.
        private bool TryReadBlock(CancellationToken cancellationToken)
        {
            _position = 0;
            _last = 0;
            if (_next < _places._blocks.Count)
            {
                (_bytes, _length) = _places._blocks[_next++];
                return true;
            }
            if (_places._run is { } run && _next == _places._blocks.Count)
            {
                try
                {
                    if (_run is null)
                    {
                        _run = run.OpenReader(StorageTempSpace.PageSize);
                        _bytes = new byte[run.MaximumRecordLength];
                    }
                    if (_run.TryRead(_bytes, out _length, cancellationToken)) { return true; }
                }
                catch (StorageTempException failure) { throw SqlSpilledResultSet.Translate(failure); }
            }
            if (_next > _places._blocks.Count)
            {
                _length = 0;
                return false;
            }
            _next = _places._blocks.Count + 1;
            _bytes = _places._block;
            _length = _places._length;
            return _length != 0;
        }

        private sealed class DebugView
        {
            public DebugView(Reader value) { }
        }
    }

    private sealed class DebugView
    {
        private readonly SqlRowPlaces _target;

        public DebugView(SqlRowPlaces value)
        {
            _target = value;
        }

        public long Count => _target.Count;
        public bool IsSpilled => _target.IsSpilled;
    }
}

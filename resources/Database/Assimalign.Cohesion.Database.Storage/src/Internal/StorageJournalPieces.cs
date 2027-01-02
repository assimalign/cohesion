using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

using Assimalign.Cohesion.FileSystem;

namespace Assimalign.Cohesion.Database.Storage.Internal;

// A frame offset counts payload bytes of pieces, including frames retired by a
// checkpoint. File offsets live only here. Frame reservation runs under the append lock,
// the other operations under the medium lock. A drain takes the append lock just
// to dequeue a descriptor, before any writes.
internal sealed class StorageJournalPieces
{
    internal const int Size = 256 * 1024;
    internal const int HeaderSize = 512;
    internal const int Capacity = Size - HeaderSize;
    internal const uint Mark = 0x374c4157; // WAL7
    private static readonly byte[] _zeros = new byte[Size];

    private readonly record struct Piece(long Ordinal, uint Number, uint Previous, int First, uint Continuation, long FileOffset);
    private readonly Dictionary<long, Piece> _pieces = [];
    private readonly SortedSet<long> _free = [];
    private readonly Queue<Piece> _pending = [];
    private readonly List<long> _cut = [];
    private Piece _encoding = new(-1, 0, 0, 0, 0, 0);
    private Piece _writing = new(-1, 0, 0, 0, 0, 0);
    private const int witnessOffset = 32;
    private const int witnessLength = 24;
    private long _published;
    private long _highest;
    private long _first;
    private long _filled;
    private bool _fillFailed;

    internal long End { get; private set; }
    internal bool MissingPrefix { get; private set; }

    // A lower slot can be reused before a higher one holding an earlier
    // ordinal. An older data header alone cannot tell such a gap from a
    // torn append. Keep proof of the published checkpoint in its own piece,
    // independent of the immutable header CRC. The caller orders its force
    // before any reuse or removal of the superseded prefix.
    internal bool Publish(IFileSystemFileHandle handle, long start)
    {
        long ordinal = start / Capacity;
        if (_published / Capacity >= ordinal) { return false; }
        var piece = _pieces[ordinal];
        Span<byte> witness = stackalloc byte[witnessLength];
        BinaryPrimitives.WriteInt64LittleEndian(witness, ordinal);
        BinaryPrimitives.WriteUInt32LittleEndian(witness[8..], piece.Number);
        BinaryPrimitives.WriteInt64LittleEndian(witness[12..], start);
        BinaryPrimitives.WriteUInt32LittleEndian(witness[20..], Crc32C.Compute(witness[..20]));
        handle.Write(witness, piece.FileOffset + witnessOffset);
        _published = start;
        return true;
    }

    internal bool WillReuse(long position, int count)
        => _free.Count > 0 && (position % Capacity == 0 || position % Capacity + count > Capacity);

    internal uint NumberAt(long offset) => _pieces[offset / Capacity].Number;

    internal bool NeedsPublication(long offset) => _published / Capacity < offset / Capacity;

    internal uint BeginFrame(long start)
    {
        long ordinal = start / Capacity;
        if (ordinal != _encoding.Ordinal) { Prepare(ordinal, 0, 0); }
        return _encoding.Number;
    }

    // The last four bytes of a piece could hold only the frame length. If
    // a crash leaves the continuation and loses that length, a replacement
    // of the same size could complete the old record on a second crash.
    // Bind each continuation header to the entire incoming frame.
    internal void EndFrame(long end, uint checksum)
    {
        while (end > (_encoding.Ordinal + 1) * Capacity)
        {
            long next = _encoding.Ordinal + 1;
            Prepare(next, (int)Math.Min(Capacity, end - next * Capacity), checksum);
        }
    }

    internal bool Follows(long boundary, long end, uint checksum)
    {
        for (; boundary < end; boundary += Capacity)
        {
            var piece = _pieces[boundary / Capacity];
            if (piece.First != Math.Min(Capacity, end - boundary) || piece.Continuation != checksum) { return false; }
        }
        return true;
    }

    private void Prepare(long ordinal, int first, uint continuation)
    {
        Span<byte> random = stackalloc byte[sizeof(uint)];
        RandomNumberGenerator.Fill(random);
        _encoding = new Piece(ordinal, BinaryPrimitives.ReadUInt32LittleEndian(random), _encoding.Number, first, continuation, 0);
        _pending.Enqueue(_encoding);
    }

    private static void EncodeHeader(Span<byte> header, Piece piece)
    {
        header.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header, Mark);
        BinaryPrimitives.WriteInt64LittleEndian(header[4..], piece.Ordinal);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], piece.Number);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], piece.Previous);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], piece.First);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], piece.Continuation);
        BinaryPrimitives.WriteUInt32LittleEndian(header[^4..], Crc32C.Compute(header[..^4]));
    }

    // Discover all slots without mutating even one byte. A close can leave two
    // copies of its last piece. The original (higher address) wins until the
    // copy at zero has been flushed and the file cut.
    internal long Open(IFileSystemFileHandle handle, long? redoOffset, CancellationToken cancellationToken)
    {
        _pieces.Clear();
        _free.Clear();
        _cut.Clear();
        _published = _highest = 0;
        MissingPrefix = false;
        _filled = handle.Length;
        Span<byte> header = stackalloc byte[HeaderSize];
        for (long slot = 0; slot < _filled; slot += Size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _free.Add(slot);
            if (ReadFully(handle, header, slot) != HeaderSize) { break; }
            var witness = header.Slice(witnessOffset, witnessLength);
            long published = BinaryPrimitives.ReadInt64LittleEndian(witness[12..]);
            bool valid = published > 0 && witness[..12].SequenceEqual(header.Slice(4, 12))
                && Crc32C.Compute(witness[..20]) == BinaryPrimitives.ReadUInt32LittleEndian(witness[20..]);
            witness.Clear();
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Mark
                || Crc32C.Compute(header[..^4]) != BinaryPrimitives.ReadUInt32LittleEndian(header[^4..]))
            {
                continue;
            }
            long ordinal = BinaryPrimitives.ReadInt64LittleEndian(header[4..]);
            int first = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
            if ((ulong)ordinal >= long.MaxValue / Capacity || (uint)first > Capacity) { continue; }
            uint number = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
            uint previous = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            uint continuation = BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
            if (_pieces.TryGetValue(ordinal, out var earlier)
                && (earlier.Number != number || earlier.Previous != previous || earlier.First != first
                    || earlier.Continuation != continuation))
            {
                // Only identical copies of the same piece can be left by
                // compaction. A corrupt ordinal cannot replace its predecessor.
                continue;
            }
            if (valid && published / Capacity == ordinal) { _published = Math.Max(_published, published); }
            _pieces[ordinal] = new Piece(ordinal, number, previous, first, continuation, slot);
        }
        // Later headers alone prove nothing: an unconfirmed first write
        // can span several slots and lose just the first header sector.
        // Without a data header, only a publication witness proves that
        // recycling an absent origin was safe.
        long start = redoOffset ?? _published;
        _first = start / Capacity;
        End = start;
        uint prior = 0;
        for (long i = _first; _pieces.TryGetValue(i, out var piece); i++)
        {
            if (i > _first && piece.Previous != prior) { break; }
            prior = piece.Number;
            long available = Math.Min(Capacity, _filled - piece.FileOffset - HeaderSize);
            End = i * Capacity + available;
            if (available < Capacity) { break; }
        }
        return start;
    }

    internal void FinishScan(long start, long end)
    {
        _first = start / Capacity;
        MissingPrefix = _published > start && _published >= end;
        long next = end / Capacity + (end % Capacity == 0 ? 0 : 1);
        // Only a consecutive verified prefix is live. This also frees old
        // headers left in place by successful checkpoints.
        foreach (var (ordinal, piece) in _pieces)
        {
            if (ordinal >= _first && ordinal < next && start != end)
            {
                _highest = Math.Max(_highest, piece.FileOffset);
                _free.Remove(piece.FileOffset);
                continue;
            }
            if (ordinal >= _first) { _cut.Add(piece.FileOffset); }
            _pieces.Remove(ordinal);
        }
        if (start != end)
        {
            _encoding = _writing = _pieces[next - 1];
        }
        End = end;
    }

    // A crash can leave a hole followed by complete frames of the very same
    // number. Force those bytes out of reach before a replacement can fill the
    // hole. Later pieces only need to lose their headers. A refused open and a
    // read-only view never get here.
    internal bool CutTail(IFileSystemFileHandle handle, bool durable)
    {
        foreach (long slot in _cut)
        {
            handle.Write(_zeros.AsSpan(0, HeaderSize), slot);
        }
        bool changed = _cut.Count != 0;
        _cut.Clear();

        int at = (int)(End % Capacity);
        if (at == 0 || _writing.Ordinal < 0) { return changed; }
        long offset = _writing.FileOffset + HeaderSize + at;
        int count = (int)Math.Min(Capacity - at, _filled - offset);
        if (count <= 0) { return changed; }

        if (durable && count < sizeof(int) && changed)
        {
            // A split length might become valid when these last bytes turn
            // to zero. First make the continuation unreachable.
            handle.Flush(durable: true);
        }
        else if (durable && count >= sizeof(int) && count > HeaderSize - offset % HeaderSize)
        {
            // A rejected record can have its original CRC, but stale nonzero
            // sectors where the payload was zero. Losing power while zeroing
            // just those sectors could revive it and all the records after it.
            // Persist a negative length first. One byte works even if the
            // four-byte field itself crosses a sector. The next frame replaces
            // the marker only after the rest of the cut has reached the file.
            Span<byte> length = stackalloc byte[sizeof(int)];
            if (ReadFully(handle, length, offset) != length.Length) { throw new EndOfStreamException(); }
            if (BinaryPrimitives.ReadInt32LittleEndian(length) != 0)
            {
                handle.Write([0xff], offset + sizeof(int) - 1);
                handle.Flush(durable: true);
                offset += sizeof(int);
                count -= sizeof(int);
            }
        }
        if (count != 0) { handle.Write(_zeros.AsSpan(0, count), offset); }
        return true;
    }

    internal int Read(IFileSystemFileHandle handle, Span<byte> bytes, long position)
    {
        int total = 0;
        while (total < bytes.Length)
        {
            long ordinal = position / Capacity;
            if (!_pieces.TryGetValue(ordinal, out var piece)) { break; }
            int at = (int)(position - ordinal * Capacity);
            int count = Math.Min(Capacity - at, bytes.Length - total);
            int read = ReadFully(handle, bytes.Slice(total, count), piece.FileOffset + HeaderSize + at);
            total += read;
            if (read != count) { break; }
            position += read;
        }
        return total;
    }

    private static int ReadFully(IFileSystemFileHandle handle, Span<byte> bytes, long position)
    {
        int total = 0;
        while (total < bytes.Length)
        {
            int read = handle.Read(bytes[total..], position + total);
            if (read <= 0) { break; }
            total += read;
        }
        return total;
    }

    internal void Write(IFileSystemFileHandle handle, object appendLock, long position, ReadOnlySpan<byte> frames, bool durable)
    {
        while (!frames.IsEmpty)
        {
            int at = (int)(position % Capacity);
            if (at == 0) { StartPiece(handle, appendLock); }
            int count = Math.Min(Capacity - at, frames.Length);
            long offset = _writing.FileOffset + HeaderSize + at;
            long end = offset + count;
            if (durable && end > _filled && !_fillFailed)
            {
                // A small database can live in just the first 64 KiB. Grow
                // the rest one piece at a time, before writing the frames.
                long limit = end <= StorageJournal.InitialBufferSize ? StorageJournal.InitialBufferSize : _writing.FileOffset + Size;
                try
                {
                    handle.Write(_zeros.AsSpan(0, (int)(limit - _filled)), _filled);
                    _filled = limit;
                }
                catch (IOException)
                {
                    // A reservation is optional. Try the real frame write.
                    _fillFailed = true;
                }
            }
            // A failed write can still have put complete frames on the
            // medium. Let offline readers verify up to this attempted end.
            End = position + count;
            handle.Write(frames[..count], offset);
            _filled = Math.Max(_filled, end);
            frames = frames[count..];
            position += count;
        }
    }

    private void StartPiece(IFileSystemFileHandle handle, object appendLock)
    {
        long slot = _free.Count == 0 ? ((_filled + Size - 1) / Size) * Size : _free.Min;
        _free.Remove(slot);
        _highest = Math.Max(_highest, slot);
        Piece piece;
        lock (appendLock) { piece = _pending.Dequeue(); }
        _writing = piece with { FileOffset = slot };
        _pieces.Add(piece.Ordinal, _writing);
        Span<byte> header = stackalloc byte[HeaderSize];
        EncodeHeader(header, piece);
        handle.Write(header, slot);
        _filled = Math.Max(_filled, slot + HeaderSize);
    }

    internal bool Recycle(long redoOffset)
    {
        long first = redoOffset / Capacity;
        long stop = Math.Min(first, _first + 32);
        for (; _first < stop; _first++)
        {
            if (_pieces.Remove(_first, out var piece)) { _free.Add(piece.FileOffset); }
        }
        if (_first != first) { return false; }
        for (int batch = 0; _highest != 0 && _free.Contains(_highest); batch++)
        {
            if (batch == 32) { return false; }
            _highest -= Size;
        }
        return true;
    }

    // Only the final checkpoint of a quiescent close is aligned. The data
    // header names it before we can overwrite slot zero. Copy the exact same
    // piece number and bytes, then force them before losing the original.
    internal bool CopyToFront(IFileSystemFileHandle handle, long start)
    {
        if (_writing.FileOffset == 0 || start != _writing.Ordinal * Capacity) { return false; }
        int count = checked((int)(End - start));
        Span<byte> header = stackalloc byte[HeaderSize];
        if (ReadFully(handle, header, _writing.FileOffset) != HeaderSize) { throw new EndOfStreamException(); }
        var buffer = new byte[count];
        if (ReadFully(handle, buffer, _writing.FileOffset + HeaderSize) != count) { throw new EndOfStreamException(); }
        handle.Write(header, 0);
        handle.Write(buffer, HeaderSize);
        return true;
    }

    internal void Trim(IFileSystemFileHandle handle, long keep, Action? fence = null, bool copied = false)
    {
        long last = copied ? _writing.FileOffset : _highest;
        long used = last == _writing.FileOffset
            ? (copied ? 0 : last) + HeaderSize + End - _writing.Ordinal * Capacity
            : last + Size;
        // Do not cut the unused portion of a live piece on a normal
        // checkpoint. The next small commit would have to fill it again.
        if (keep > 0 && !_fillFailed) { used = last + Size; }
        long length = Math.Max(keep, used);
        if (_free.Count != 0 && _free.Max + Size > length && _filled > length) { fence?.Invoke(); }
        try
        {
            if (_fillFailed) { _filled = handle.Length; }
            if (_filled > length)
            {
                handle.SetLength(length);
                _filled = length;
            }
            _fillFailed = false;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            // A failed optional cut may have landed. Grow again if necessary.
            _filled = Math.Min(_filled, length);
        }
    }

    internal bool DropTrimmed()
    {
        for (int batch = 0; _free.Count != 0 && _free.Max >= _filled; batch++)
        {
            if (batch == 32) { return false; }
            _free.Remove(_free.Max);
        }
        return true;
    }
}

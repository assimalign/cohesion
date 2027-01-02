using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Assimalign.Cohesion.FileSystem;

namespace Assimalign.Cohesion.Database.Storage.Internal;

internal static class StorageRecoveryJournal
{
    internal const long RecoveryOffsetMask = 0x0000FFFFFFFFFFFFL;
    internal const int RecoveryLengthShift = 48;
    internal const int RecoveryMaximumFrameLength = ushort.MaxValue;
    internal static bool IsPageRecord(JournalRecordType type)
        => type is JournalRecordType.FullPageImage or JournalRecordType.PageDelta or JournalRecordType.CommittedPageImage;

    // The caller checks the verified frame version before decoding the fixed header.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JournalRecord DecodeRecord(ReadOnlyMemory<byte> frame)
    {
        var body = frame.Span;
        return new JournalRecord(BinaryPrimitives.ReadInt64LittleEndian(body[1..]),
            BinaryPrimitives.ReadInt64LittleEndian(body[9..]), (JournalRecordType)body[17],
            (PageId)BinaryPrimitives.ReadInt64LittleEndian(body[18..]), frame[bodyHeaderSize..]);
    }

    internal delegate void StagePage(in JournalRecord record);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static StorageRecoveryAnalysis? Analyze(FrameReader reader, CancellationToken cancellationToken, bool checkpointSelected,
        Action<JournalRecord>? firstRecord = null, StagePage? stage = null)
    {
        long lastLsn = 0;
        long maxSequence = 0;
        long checkpointLsn = 0;
        var sequences = new StorageRecoverySequences(checkpointSelected);
        var committed = sequences.Committed;
        var pages = new Dictionary<long, StorageRecoveryPagePlan>();
        // Retain one outstanding writer per imaged page. On a writer change, resolve
        // the previous changes against commits seen so far. A later commit of a writer
        // we discarded requires a replan (adopted sequences can be reused).
        var discarded = new HashSet<long>();

        while (reader.TryRead(out var frame))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.Version != currentVersion) { return null; }
            var record = DecodeRecord(frame);
            if (reader.FrameNumber == 1) { firstRecord?.Invoke(record); }
            sequences.Observe(record, cancellationToken);
            lastLsn = record.Lsn;
            maxSequence = Math.Max(maxSequence, record.TransactionSequence);
            if (record.Type == JournalRecordType.Checkpoint)
            {
                if (checkpointSelected && reader.FrameNumber == 1) { checkpointLsn = record.Lsn; }
            }
            else if (IsPageRecord(record.Type) && (long)record.PageId > 0)
            {
                long pageId = (long)record.PageId;
                stage?.Invoke(record);
                bool image = record.Type == JournalRecordType.FullPageImage;
                ref var plan = ref image
                    ? ref CollectionsMarshal.GetValueRefOrAddDefault(pages, pageId, out _)
                    : ref CollectionsMarshal.GetValueRefOrNullRef(pages, pageId);
                if (Unsafe.IsNullRef(ref plan))
                {
                    // Don't retain page identities for changes without an image. If
                    // committed they must reach replay so it can report the missing base.
                    discarded.Add(record.TransactionSequence);
                    continue;
                }
                plan.Observe(record, committed, discarded);
            }
        }
        foreach (long pageId in pages.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ref var plan = ref CollectionsMarshal.GetValueRefOrNullRef(pages, pageId);
            plan.Resolve(committed);
        }
        foreach (long sequence in discarded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!committed.Contains(sequence)) { continue; }
            // The final commit set decides *all* changes of a sequence, even when a
            // later commit reused it after rollback. Replan only the verified prefix.
            // Include committed changes without images so replay can diagnose gaps.
            pages.Clear();
            reader.RewindVerified();
            while (reader.TryRead(out var frame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.Version != currentVersion) { return null; }
                var record = DecodeRecord(frame);
                bool committedRecord = committed.Contains(record.TransactionSequence);
                if (IsPageRecord(record.Type) && (long)record.PageId > 0
                    && (record.Type == JournalRecordType.FullPageImage || committedRecord))
                {
                    ref var plan = ref CollectionsMarshal.GetValueRefOrAddDefault(pages, (long)record.PageId, out _);
                    plan.Include(record.Lsn, committedRecord);
                }
            }
            break;
        }
        return new StorageRecoveryAnalysis(lastLsn, maxSequence, checkpointLsn, sequences, pages);
    }

    internal static IEnumerable<ReadOnlyMemory<byte>> ReadFrames(IFileSystemFileHandle handle, StorageJournalPieces? pieces = null, long start = 0, long? verifiedLength = null)
    {
        using var reader = new FrameReader(handle, pieces, start, verifiedLength);
        while (reader.TryRead(out var frame)) { yield return frame; }
    }

    // The synchronous planner reads directly, without crossing several iterator boundaries
    // per short delta. All readers borrow from the same framing and checksum implementation.
    internal sealed class FrameReader : IDisposable
    {
        private readonly IFileSystemFileHandle _handle;
        private readonly StorageJournalPieces? _pieces;
        private readonly long _start;
        private long _boundary;
        private uint _number;
        private byte[] _chunk;
        private long _chunkOffset;
        private int _chunkCount;
        private long _length;
        private bool _verified;
        private long _lastLsn;

        internal FrameReader(IFileSystemFileHandle handle, StorageJournalPieces? pieces, long start, long? verifiedLength = null)
        {
            _handle = handle;
            _pieces = pieces;
            Position = _start = start;
            long end = pieces?.End ?? handle.Length;
            _length = verifiedLength is long prefix ? Math.Min(start + prefix, end) : end;
            _verified = verifiedLength.HasValue;
            _chunk = ArrayPool<byte>.Shared.Rent((int)Math.Min(readChunkSize, Math.Max(_length - start, framePrefixSize)));
        }

        internal long Position { get; private set; }
        internal int CheckpointLength { get; private set; }
        internal long FrameNumber { get; private set; }
        internal byte Version { get; private set; }

        internal void RewindVerified()
        {
            // The replan is part of this same scan. Never walk through its torn tail.
            _length = Position;
            _verified = true;
            Position = _start;
            FrameNumber = _boundary = 0;
            _chunkOffset = 0;
            _chunkCount = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryRead(out ReadOnlyMemory<byte> frame)
        {
            frame = default;
            long position = Position;
            if (_length - position < framePrefixSize || !EnsureAvailable(position, framePrefixSize)) { return false; }
            var prefix = _chunk.AsSpan((int)(position - _chunkOffset));
            int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (position >= _boundary && _pieces is not null)
            {
                _number = _pieces.NumberAt(position);
                _boundary = (position / StorageJournalPieces.Capacity + 1) * StorageJournalPieces.Capacity;
            }
            if ((_pieces is not null && BinaryPrimitives.ReadUInt32LittleEndian(prefix[sizeof(int)..]) != _number)
                || bodyLength < bodyHeaderSize || bodyLength > int.MaxValue - framePrefixSize - sizeof(uint))
            {
                return false;
            }

            int frameLength = framePrefixSize + bodyLength + sizeof(uint);
            if (frameLength > _length - position || !EnsureAvailable(position, frameLength)) { return false; }
            int start = (int)(position - _chunkOffset) + framePrefixSize;
            var body = _chunk.AsSpan(start, bodyLength);
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(_chunk.AsSpan(start + bodyLength));
            if (!_verified && Crc32C.Compute(_chunk.AsSpan(start - framePrefixSize, framePrefixSize + bodyLength)) != checksum
                || position + frameLength > _boundary && _pieces is not null && !_pieces.Follows(_boundary, position + frameLength, checksum))
            {
                return false;
            }

            // A repeated number cannot admit older genuine records. Open can leave LSN gaps.
            long lsn = BinaryPrimitives.ReadInt64LittleEndian(body[1..]);
            if (FrameNumber != 0 && lsn <= _lastLsn) { return false; }
            _lastLsn = lsn;
            Position = position + frameLength;
            if (FrameNumber == 0 && (JournalRecordType)body[17] == JournalRecordType.Checkpoint)
            {
                CheckpointLength = frameLength;
            }
            FrameNumber++;
            Version = body[0];
            frame = _chunk.AsMemory(start, bodyLength);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool EnsureAvailable(long position, int count)
            => position + count <= _chunkOffset + _chunkCount
                || Fill(_handle, _pieces, ref _chunk, ref _chunkOffset, ref _chunkCount, position, count, _length);

        public void Dispose() => ArrayPool<byte>.Shared.Return(_chunk);
    }

    internal const int readChunkSize = 256 * 1024;

    internal static bool Fill(IFileSystemFileHandle handle, StorageJournalPieces? pieces, ref byte[] chunk, ref long chunkOffset, ref int chunkCount, long position, int count, long length, bool readAhead = true)
    {
        if (position >= chunkOffset && position + count <= chunkOffset + chunkCount)
        {
            return true;
        }

        if (position + count > length)
        {
            return false;
        }

        if (count > chunk.Length)
        {
            byte[] grown = ArrayPool<byte>.Shared.Rent(count);
            ArrayPool<byte>.Shared.Return(chunk);
            chunk = grown;
        }

        int wanted = readAhead ? (int)Math.Min(chunk.Length, length - position) : count;
        int total = 0;
        while (total < wanted)
        {
            int read = pieces is null
                ? handle.Read(chunk.AsSpan(total, wanted - total), position + total)
                : pieces.Read(handle, chunk.AsSpan(total, wanted - total), position + total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        chunkOffset = position;
        chunkCount = total;
        return total >= count;
    }

    /// <summary>
    /// Size of the frame prefix: length + piece number.
    /// </summary>
    internal const int framePrefixSize = sizeof(int) + sizeof(int);

    /// <summary>
    /// Size of the fixed body header: version + lsn + transaction sequence + type + page id.
    /// </summary>
    internal const int bodyHeaderSize = 1 + sizeof(long) + sizeof(long) + 1 + sizeof(long);

    /// <summary>
    /// Version 7 includes the length and piece number in the frame checksum.
    /// </summary>
    internal const byte currentVersion = 7;
}

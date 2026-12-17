using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage;

public sealed partial class GraphStore
{
    // All versions share one owner so short tails can share a page. Each chunk
    // belongs to exactly one version and participates in ordinary stamped undo.
    internal const ulong OverflowOwner = 1UL << 63;
    private const int chunkHeader = 46;
    internal const int ChunkCapacity = SlottedPage.MaxRecordSize - chunkHeader;

    // Preserve the fixed endpoint offsets used to suppress duplicate self-loops.
    // A negative label count or empty type GUID cannot start an inline payload.
    private static bool IsOverflow(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 34 && bytes[16] switch
        {
            1 => bytes.Length == 50 && BinaryPrimitives.ReadInt32LittleEndian(bytes[34..]) == -1,
            2 => bytes.Length == 78 && new Guid(bytes.Slice(50, 16)) == Guid.Empty,
            _ => false,
        };

    private byte[] Spill(StorageTransaction bracket, ReadOnlySpan<byte> record, TransactionContext context)
    {
        bool node = record[16] == 1;
        int prefix = node ? 34 : 50;
        var root = new byte[node ? 50 : 78];
        record[..prefix].CopyTo(root);
        if (node) { BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(34), -1); }
        int length = record.Length - prefix;
        BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(^12), length);

        // Build tail first. The root is the last created record, and thus the
        // first record removed by reverse logical undo.
        var buffer = new byte[SlottedPage.MaxRecordSize];
        record[..34].CopyTo(buffer);
        ulong next = 0;
        for (int offset = (length - 1) / ChunkCapacity * ChunkCapacity; offset >= 0; offset -= ChunkCapacity)
        {
            int size = Math.Min(ChunkCapacity, length - offset);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(34), length - offset);
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(38), next);
            record.Slice(prefix + offset, size).CopyTo(buffer.AsSpan(chunkHeader));
            var chunk = _storage.InsertOwned(bracket, OverflowOwner, buffer.AsSpan(0, chunkHeader + size));
            _coordinator.VersionStore.RecordCreated(context.Sequence, chunk.PageId, chunk.SlotIndex);
            next = GraphStorage.PackLocation(chunk.PageId, chunk.SlotIndex);
        }
        BinaryPrimitives.WriteUInt64LittleEndian(root.AsSpan(^8), next);
        return root;
    }

    private ReadOnlyMemory<byte> Expand(ReadOnlyMemory<byte> bytes, PageId page, int slot)
        => IsOverflow(bytes.Span) ? WalkChain(bytes.Span, page, slot, null, TransactionSequence.None) : bytes;

    // Visibility was decided at the root. A concurrent deleter can change each
    // stamp independently, but the reader's snapshot pins the immutable bytes.
    private ReadOnlyMemory<byte> WalkChain(ReadOnlySpan<byte> root, PageId page, int slot,
        StorageTransaction? deleting, TransactionSequence deleter)
    {
        int prefix = root[16] == 1 ? 34 : 50;
        int length = BinaryPrimitives.ReadInt32LittleEndian(root[^12..]);
        ulong next = BinaryPrimitives.ReadUInt64LittleEndian(root[^8..]);
        if (length <= SlottedPage.MaxRecordSize - prefix || length > GraphRecordCodec.MaxLogicalSize - prefix)
        { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
        byte[]? expanded = deleting is null ? new byte[prefix + length] : null;
        if (expanded is not null) { root[..prefix].CopyTo(expanded); }

        for (int offset = 0; offset < length; offset += ChunkCapacity)
        {
            if (next >> 16 == 0) { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
            (page, slot) = GraphStorage.UnpackLocation(next);
            int remaining = length - offset;
            int size = Math.Min(remaining, ChunkCapacity);
            if (!_storage.TryReadRecord(page, slot, OverflowOwner, out var bytes) || bytes.Length != chunkHeader + size ||
                !bytes.Span[..8].SequenceEqual(root[..8]) || !bytes.Span[16..34].SequenceEqual(root[16..34]) ||
                BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[34..]) != remaining)
            { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
            next = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Span[38..]);
            if ((next == 0) != (remaining == size))
            { throw new StorageCorruptionException(page, slot, ErrorMessages.OverflowInvalid); }
            if (deleting is null)
            {
                bytes.Span[chunkHeader..].CopyTo(expanded.AsSpan(prefix + offset));
            }
            else
            {
                _storage.UpdateEntry(deleting, page, slot, RecordVersionStamp.WithDeleter(bytes.Span, deleter));
                _coordinator.VersionStore.RecordTombstoned(deleter, page, slot);
            }
        }
        return expanded;
    }
}

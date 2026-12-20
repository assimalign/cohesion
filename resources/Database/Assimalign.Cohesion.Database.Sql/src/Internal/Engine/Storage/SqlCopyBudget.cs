using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Conservative journal and B-tree bounds for checkpointed data movement.
internal static class SqlCopyBudget
{
    internal const long CopyCheckpointBytes = 16L * 1024 * 1024;

    internal static long BracketBytes(long touches, long allocations)
        => checked(allocations * Page.Size + touches * 2 * (Page.Size + 46) + 152);

    internal static int TreeGrowth(int inserts, int entryBytes)
    {
        int capacity = (SlottedPage.BodySize - 32) / entryBytes;
        int children = Math.Max(3, (capacity - 1) / 2);
        int growth = 1; // An already full root can split on the first insert.
        // A grown root has one separator. Growing it again consumes its remaining
        // separator slots, then at least `children` new separators per level.
        for (int events = inserts; events >= capacity - 1; events = (events - (capacity - 1)) / children) { growth++; }
        return growth;
    }

    internal static int TreeHeight(global::Assimalign.Cohesion.Database.Storage.Storage storage, long root, ulong owner, out int rootFree)
    {
        rootFree = 0;
        for (int height = 1; height <= 64; height++)
        {
            if (root <= 0 || root >= storage.PageManager.PageCount)
            { throw new StorageCorruptionException((PageId)root, ErrorMessages.JointIndexShapeInvalid); }
            using var handle = storage.PageManager.GetPage((PageId)root);
            var body = handle.Page.AsBodySpan();
            if (handle.Page.Type != PageType.Index || handle.Page.OwnerId != owner ||
                BinaryPrimitives.ReadUInt16LittleEndian(body) != 0x5442 || body[2] != BTreeIndexManager.FormatVersion || body[3] is not (1 or 2))
            { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
            if (height == 1)
            {
                rootFree = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) - 32 - 2 * BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
                if (rootFree < 0 || rootFree > body.Length - 32)
                { throw new StorageCorruptionException(handle.Id, ErrorMessages.JointIndexShapeInvalid); }
            }
            if (body[3] == 1) { return height; }
            root = BinaryPrimitives.ReadInt64LittleEndian(body[24..]);
        }
        throw new StorageCorruptionException((PageId)root, ErrorMessages.JointIndexShapeInvalid);
    }
}

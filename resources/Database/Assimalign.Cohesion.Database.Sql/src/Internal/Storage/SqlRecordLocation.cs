using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Packs a record's physical location — page id and slot index — into one
/// <c>ulong</c> entry identity. The same packing keys both the lock manager's
/// row resources (<c>LockResource.Entry(objectId, entryId)</c>) and the version
/// store's ledger, so a row's lock and its version bookkeeping can never alias
/// different rows.
/// </summary>
internal static class SqlRecordLocation
{
    private const int slotBits = 16;

    // The signed BIGINT cells preserve both unsigned bit patterns in a frame
    // or a temporary run. A null location belongs to a null-extended side.
    internal const int FrameCells = 2;

    internal static void Write(object?[] row, int ordinal, PageId page, int slot, TransactionSequence writer)
    {
        row[ordinal] = unchecked((long)Pack(page, slot));
        row[ordinal + 1] = unchecked((long)writer.Value);
    }

    internal static (ulong Location, TransactionSequence Writer) Read(object?[] row, int ordinal)
        => (unchecked((ulong)(long)row[ordinal]!), new TransactionSequence(unchecked((ulong)(long)row[ordinal + 1]!)));

    internal static ulong Pack(PageId pageId, int slotIndex)
        => ((ulong)(long)pageId << slotBits) | (ushort)slotIndex;

    internal static (PageId PageId, int SlotIndex) Unpack(ulong packed)
        => ((PageId)(long)(packed >> slotBits), (int)(packed & 0xFFFF));
}

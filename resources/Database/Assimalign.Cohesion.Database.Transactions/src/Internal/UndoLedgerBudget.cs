using System;
using System.Buffers;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

// What the undo ledgers of one database may use. The version store shares one instance among
// its transactions. The memory limit bounds what a ledger keeps in memory. The oldest bytes past
// it go to the temporary space, whose own quota and free-space floor bound the disk.
[DebuggerDisplay("UndoLedgerBudget")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class UndoLedgerBudget
{
    internal const int DefaultMemory = 64 * 1024 * 1024;
    private const long residentCeiling = 10L * 1024 * 1024 * 1024;

    internal UndoLedgerBudget(StorageTempSpace? space = null, long? total = null, int? memory = null)
    {
        Space = space;
        // Without files the whole ledger stays in memory, as the data it protects does. Its limit
        // follows the rule of the temporary space: a quarter of what there is, at most 10 GiB.
        Total = total ?? (space is not null ? long.MaxValue : Math.Max(DefaultMemory,
            Math.Min(residentCeiling, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4)));
        Memory = space is null ? Total : memory ?? DefaultMemory;
    }

    internal StorageTempSpace? Space { get; }

    // The most bytes one ledger keeps in memory.
    internal long Memory { get; }

    // The most bytes one ledger holds in memory and in temporary files together.
    internal long Total { get; }
    internal ArrayPool<byte> Pool { get; set; } = ArrayPool<byte>.Shared;

    // Fault seams for the owning test assembly, run just before a chunk is written or read.
    internal Action? BeforeSpillWrite { get; set; }
    internal Action? BeforeSpillRead { get; set; }

    private sealed class DebugView
    {
        public DebugView(UndoLedgerBudget value) { _ = value; }
    }
}

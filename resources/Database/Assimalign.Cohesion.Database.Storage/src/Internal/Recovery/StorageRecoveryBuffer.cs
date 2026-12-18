using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Assimalign.Cohesion.Database.Storage.Internal;

using Assimalign.Cohesion.Database.Storage.Units;

// Build candidate pages in file order during verification. Nothing reaches the data file
// until the completed plan proves every record used for each selected page was applicable.
[DebuggerDisplay("StorageRecoveryBuffer")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class StorageRecoveryBuffer : IDisposable
{
    private const int pagesPerBlock = StorageRecoveryJournal.readChunkSize / Page.Size;
    private readonly int _capacity;
    private long _first;
    private long _second;
    private byte[]?[] _blocks = [];
    private int[] _counts = [];
    private int[] _secondCounts = [];
    private long[] _secondLsns = [];
    private byte[]? _scratch;
    private bool _failed;
    private long _lastLsn;

    internal StorageRecoveryBuffer(int capacity)
    {
        // Returned blocks may remain in the shared array pool as the real buffer pool
        // fills during scrub. Keep this optional workspace within 1/16 of the heap
        // budget, including when a large journal ultimately needs streaming replay.
        long pageBudget = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (16 * Page.Size);
        _capacity = (int)Math.Clamp(Math.Min(capacity, pageBudget), 1, Storage.DefaultBufferPoolCapacity);
    }

    // An intervening append or reader invalidates the journal's cached analysis. The
    // candidate belongs only to that exact analysis, even if a fresh plan has equal counts.
    internal StorageRecoveryAnalysis? Analysis { get; set; }

    internal void Stage(in JournalRecord record)
    {
        if (_failed) { return; }
        // The ordered cache retires by LSN. Keep its exact behavior for ambiguous histories.
        if (record.Lsn <= _lastLsn) { _failed = true; return; }
        _lastLsn = record.Lsn;
        long pageId = record.PageId;
        if (pageId >= long.MaxValue / Page.Size) { _failed = true; return; }
        if (_first == 0)
        {
            _first = Start(pageId);
            _blocks = new byte[(_capacity + pagesPerBlock - 1) / pagesPerBlock][];
            _counts = new int[_capacity];
        }

        if ((ulong)(pageId - _first) < (uint)_capacity)
        {
            int index = (int)(pageId - _first);
            _failed = !StorageRecovery.TryApply(record, PageAt(index), _counts[index]++ != 0, provisional: true);
            return;
        }

        // A second range can reuse the same blocks in the ordinary replay pass. Check its
        // chains now too, so a gap or malformed run cannot move a write ahead of a refusal.
        // Only the previous LSN is an input to validation. No page bytes survive here.
        if (_second == 0)
        {
            _second = Start(pageId);
            _secondCounts = new int[_capacity];
            _secondLsns = new long[_capacity];
            _scratch = new byte[Page.Size];
        }
        if ((ulong)(pageId - _second) >= (uint)_capacity) { _failed = true; return; }
        int slot = (int)(pageId - _second);
        BinaryPrimitives.WriteInt64LittleEndian(_scratch.AsSpan(Page.LsnFieldOffset), _secondLsns[slot]);
        _failed = !StorageRecovery.TryApply(record, _scratch, _secondCounts[slot]++ != 0, provisional: true);
        _secondLsns[slot] = record.Lsn;
    }

    internal bool TryWrite(StorageStream data, StorageJournal journal, StorageRecoveryAnalysis analysis,
        object replayToken, Dictionary<long, StorageRecoveryPagePlan> plans, CancellationToken cancellationToken)
    {
        if (_failed || _first == 0 || !ReferenceEquals(Analysis, analysis)) { return false; }
        bool replaySecond = false;
        foreach (var (id, plan) in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The candidate includes every record for this page. The plan admits a subset.
            // Equal cardinality proves equality, including late commits and reused sequences.
            if ((ulong)(id - _first) < (uint)_capacity)
            {
                if (_counts[id - _first] != plan.RecordCount) { return false; }
            }
            else
            {
                if ((ulong)(id - _second) >= (uint)_secondCounts.Length ||
                    _secondCounts[id - _second] != plan.RecordCount) { return false; }
                replaySecond = true;
            }
        }

        WriteRange(data, _first, plans, cancellationToken);
        if (replaySecond)
        {
            Array.Clear(_counts);
            foreach (var record in journal.ReadRecoveryRecords(replayToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                long id = record.PageId;
                if ((ulong)(id - _second) >= (uint)_capacity || !StorageRecovery.IsPageRecord(record.Type)
                    || !plans.ContainsKey(id) || !StorageRecovery.ShouldApply(record, analysis.Committed)) { continue; }
                int index = (int)(id - _second);
                StorageRecovery.Apply(record, PageAt(index), _counts[index]++ != 0);
            }
            WriteRange(data, _second, plans, cancellationToken);
        }
        return true;
    }

    private long Start(long pageId) => pageId - (pageId - 1) % _capacity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> PageAt(int index)
    {
        int block = index / pagesPerBlock;
        byte[] buffer = _blocks[block] ??= ArrayPool<byte>.Shared.Rent(Math.Min(_capacity - block * pagesPerBlock, pagesPerBlock) * Page.Size);
        return buffer.AsSpan(index % pagesPerBlock * Page.Size, Page.Size);
    }

    private void WriteRange(StorageStream data, long start, Dictionary<long, StorageRecoveryPagePlan> plans,
        CancellationToken cancellationToken)
    {
        for (int index = 0; index < _capacity;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!plans.ContainsKey(start + index)) { index++; continue; }
            int first = index;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_counts[index] != plans[start + index].RecordCount)
                {
                    throw new StorageCorruptionException((PageId)(start + index), ErrorMessages.RecoveryIndexCountMismatch);
                }
                PageChecksum.Stamp(PageAt(index++));
            }
            while (index < _capacity && index % pagesPerBlock != 0 && plans.ContainsKey(start + index));

            var bytes = _blocks[first / pagesPerBlock]!.AsSpan(first % pagesPerBlock * Page.Size, (index - first) * Page.Size);
            data.Write(bytes, (start + first) * Page.Size);
        }
    }

    public void Dispose()
    {
        foreach (var block in _blocks)
        {
            if (block is not null) { ArrayPool<byte>.Shared.Return(block); }
        }
        _blocks = [];
        Analysis = null;
    }

    private sealed class DebugView
    {
        public DebugView(StorageRecoveryBuffer value) { _ = value; }
    }
}

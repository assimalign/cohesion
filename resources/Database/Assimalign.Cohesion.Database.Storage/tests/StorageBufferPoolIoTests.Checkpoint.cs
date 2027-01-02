using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed partial class StorageBufferPoolIoTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Checkpoint writes hot pages once and gates each batch at its highest copied LSN")]
    public void WriteCheckpoint_RedirtiedPages_ShouldWriteEachOldPageOnce()
    {
        // Arrange. The first LSN in each full batch is its maximum.
        using var stream = StorageStream.FromInMemory();
        using var pool = new StorageBufferPool(256);
        for (int id = 1; id <= 65; id++) { Change(pool, stream, id, 100 - id, 1); }
        pool.BeginCheckpoint();
        Change(pool, stream, 65, 200, 2);
        Change(pool, stream, 66, 300, 3);
        var gates = new List<long>();
        var writes = new HashSet<long>();
        pool.WriteAheadGate = gates.Add;
        pool.WriteBackAudit = (id, lsn) =>
        {
            gates[^1].ShouldBeGreaterThanOrEqualTo(lsn);
            writes.Add(id).ShouldBeTrue();
            // Change two hot pages during their own writes and every later write.
            Change(pool, stream, 1, 400 + id, 4);
            Change(pool, stream, 2, 500 + id, 5);
        };

        // Act. A retry at the same point owes none of the newly dirty versions.
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.EndCheckpoint();

        // Assert
        gates.ShouldBe(new long[] { 99, 67, 200 });
        writes.Count.ShouldBe(65);
        writes.Contains(66).ShouldBeFalse();
        pool.DirtyPageCount.ShouldBe(3);
        using var stored = new StorageBufferPool(3);
        CheckStored(stored, stream, 1, 99, 1);
        CheckStored(stored, stream, 2, 98, 1);
        CheckStored(stored, stream, 65, 200, 2);
        pool.WriteBackAudit = null;
        pool.BeginCheckpoint();
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.EndCheckpoint();
        gates.ShouldBe(new long[] { 99, 67, 200, 565 });
        pool.DirtyPageCount.ShouldBe(0);
        using var updated = new StorageBufferPool(3);
        CheckStored(updated, stream, 1, 465, 4);
        CheckStored(updated, stream, 2, 565, 5);
        CheckStored(updated, stream, 66, 300, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Checkpoint finishes while a pin holds a half-modified page")]
    public async Task WriteCheckpoint_InsideMutableScope_ShouldWriteTheStablePreScopeImage()
    {
        // Arrange
        using var stream = StorageStream.FromInMemory();
        using var pool = new StorageBufferPool(1);
        Change(pool, stream, 1, 23, 1);
        pool.BeginCheckpoint();
        var gates = new List<long>();
        pool.WriteAheadGate = gates.Add;
        using (var pin = pool.Pin((PageId)1L, stream))
        {
            pin.BeginWrite(pin);
            var page = pin.Page;
            page.Lsn = 45;
            page.AsBodySpan()[..100].Fill(2);
            pin.MarkDirty();

            // Act
            bool completed = await DedicatedTestTask.Run(() => pool.WriteCheckpoint(stream))
                .WaitAsync(TimeSpan.FromSeconds(30));
            pool.EndCheckpoint();

            // Assert
            completed.ShouldBeTrue();
            gates.ShouldBe(new long[] { 23 });
            using var stored = new StorageBufferPool(1);
            CheckStored(stored, stream, 1, 23, 1);
            pin.IsDirty.ShouldBeTrue();
            pin.Page.AsBodySpan()[100..].Fill(2);
            pin.MarkDirty();
        }

        pool.BeginCheckpoint();
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.EndCheckpoint();
        gates.ShouldBe(new long[] { 23, 45 });
        using var updated = new StorageBufferPool(1);
        CheckStored(updated, stream, 1, 45, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Checkpoint refuses a page whose writer opened before BEGIN and is still open")]
    public async Task WriteCheckpoint_WriterOpenSinceBeforeBegin_ShouldKeepTheStoredPage()
    {
        // Arrange. No copy from before this write exists, so the page has no image that WRITE could take.
        using var stream = StorageStream.FromInMemory();
        using var pool = new StorageBufferPool(1);
        Change(pool, stream, 1, 23, 1);
        pool.FlushAll(stream);
        using (var pin = pool.Pin((PageId)1L, stream))
        {
            pin.BeginWrite(pin);
            var page = pin.Page;
            page.Lsn = 45;
            page.AsBodySpan()[..100].Fill(2);
            pin.MarkDirty();
            pool.BeginCheckpoint();

            // Act
            var refusal = await DedicatedTestTask.Run(() => Record.Exception(() => pool.WriteCheckpoint(stream)))
                .WaitAsync(TimeSpan.FromSeconds(30));
            pool.EndCheckpoint();

            // Assert
            refusal.ShouldBeOfType<StorageIOException>();
            using var stored = new StorageBufferPool(1);
            CheckStored(stored, stream, 1, 23, 1);
            pin.IsDirty.ShouldBeTrue();
            pin.Page.AsBodySpan()[100..].Fill(2);
            pin.MarkDirty();
        }

        // The next checkpoint finds the write complete.
        pool.BeginCheckpoint();
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.EndCheckpoint();
        using var updated = new StorageBufferPool(1);
        CheckStored(updated, stream, 1, 45, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A page writer spanning BEGIN cannot hide an older dirty version")]
    public async Task WriteCheckpoint_PacedWriteBeforeBegin_ShouldStillCoverPreBeginChanges()
    {
        // Arrange
        var file = new BlockingHandle();
        using var stream = new StorageStream(file);
        using var pool = new StorageBufferPool(1);
        Change(pool, stream, 1, 7, 1);
        using var parked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        file.BeforeOperation = operation =>
        {
            if (operation != "Write") { return; }
            parked.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(30))) { throw new TimeoutException(); }
        };
        var writing = DedicatedTestTask.Run(() => pool.FlushSome(stream, 1));
        try
        {
            parked.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();

            // Act
            Change(pool, stream, 1, 11, 2);
            pool.BeginCheckpoint();
        }
        finally
        {
            file.BeforeOperation = null;
            resume.Set();
            (await writing.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(1);
        }
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.EndCheckpoint();

        // Assert
        pool.DirtyPageCount.ShouldBe(0);
        using var stored = new StorageBufferPool(1);
        CheckStored(stored, stream, 1, 11, 2);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Checkpoint waits for a reserved eviction and takes over a failed one")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteCheckpoint_EvictionInProgress_ShouldWaitForItsOutcome(bool fail)
    {
        // Arrange
        var file = new BlockingHandle();
        using var stream = new StorageStream(file);
        using var pool = new StorageBufferPool(2);
        Change(pool, stream, 1, 7, 1);
        Change(pool, stream, 2, 8, 2);
        using var parked = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int writes = 0;
        file.BeforeOperation = operation =>
        {
            if (operation != "Write" || Interlocked.Increment(ref writes) != 1) { return; }
            parked.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(30))) { throw new TimeoutException(); }
            if (fail) { throw new IOException("Injected eviction failure."); }
        };
        var evicting = DedicatedTestTask.Run(() =>
        {
            if (fail) { Should.Throw<IOException>(() => pool.Evict((PageId)1L, stream)); }
            else { pool.Evict((PageId)1L, stream); }
        });
        Task<bool>? checkpoint = null;
        try
        {
            parked.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();

            // Act
            pool.BeginCheckpoint();
            checkpoint = DedicatedTestTask.Run(() => pool.WriteCheckpoint(stream));
            SpinWait.SpinUntil(() => pool.WriteBackWaits != 0 || checkpoint.IsCompleted, TimeSpan.FromSeconds(30)).ShouldBeTrue();
            checkpoint.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            resume.Set();
            await evicting.WaitAsync(TimeSpan.FromSeconds(30));
            if (checkpoint is not null) { (await checkpoint.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeTrue(); }
            pool.EndCheckpoint();
        }

        // Assert
        writes.ShouldBe(fail ? 3 : 2);
        pool.DirtyPageCount.ShouldBe(0);
        using var stored = new StorageBufferPool(2);
        CheckStored(stored, stream, 1, 7, 1);
        CheckStored(stored, stream, 2, 8, 2);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Checkpoint interruption releases every lease and keeps the unwritten pages dirty")]
    [InlineData("cancel", 32)]
    [InlineData("wal", 0)]
    [InlineData("write", 2)]
    public void WriteCheckpoint_StoppedBatch_ShouldPermitRetry(string stage, int completed)
    {
        // Arrange
        var file = new BlockingHandle();
        using var stream = new StorageStream(file);
        using var pool = new StorageBufferPool(256);
        for (int id = 1; id <= 40; id++) { Change(pool, stream, id, id, (byte)id); }
        int writes = 0;
        file.BeforeOperation = operation =>
        {
            if (operation == "Write" && ++writes == 3 && stage == "write") { throw new IOException("Injected write failure."); }
        };
        if (stage == "wal") { pool.WriteAheadGate = _ => throw new IOException("Injected journal failure."); }

        // Act
        pool.BeginCheckpoint();
        if (stage == "cancel") { pool.WriteCheckpoint(stream, () => writes != 0).ShouldBeFalse(); }
        else { Should.Throw<IOException>(() => pool.WriteCheckpoint(stream)); }
        pool.EndCheckpoint();

        // Assert
        pool.DirtyPageCount.ShouldBe(40 - completed);
        for (int id = 1; id <= 40; id++)
        {
            using var pin = pool.Pin((PageId)(long)id, stream);
            pin.Entry.WriteInProgress.ShouldBeFalse();
        }
        writes = 0;
        pool.WriteAheadGate = null;
        file.BeforeOperation = operation => { if (operation == "Write") { writes++; } };
        pool.BeginCheckpoint();
        pool.WriteCheckpoint(stream).ShouldBeTrue();
        pool.EndCheckpoint();
        writes.ShouldBe(40 - completed);
        pool.DirtyPageCount.ShouldBe(0);
        using var stored = new StorageBufferPool(40);
        for (int id = 1; id <= 40; id++) { CheckStored(stored, stream, id, id, (byte)id); }
    }

    private static void Change(StorageBufferPool pool, StorageStream stream, long id, long lsn, byte value)
    {
        using var pin = pool.Pin((PageId)id, stream);
        pin.BeginWrite(pin);
        var page = pin.Page;
        page.Id = id;
        page.Type = PageType.Data;
        page.Lsn = lsn;
        page.AsBodySpan().Fill(value);
        pin.MarkDirty();
    }

    private static void CheckStored(StorageBufferPool pool, StorageStream stream, long id, long lsn, byte value)
    {
        using var pin = pool.Pin((PageId)id, stream);
        pin.Page.Id.ShouldBe(id);
        pin.Page.Lsn.ShouldBe(lsn);
        pin.Page.AsBodySpan().ToArray().ShouldAllBe(item => item == value);
    }
}

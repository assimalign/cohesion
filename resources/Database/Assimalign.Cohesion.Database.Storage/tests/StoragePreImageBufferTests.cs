using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

[Collection(StorageRaceCollection.Name)]
public sealed class StoragePreImageBufferTests
{
    [Theory(DisplayName = "Cohesion Test [Storage] - One bracket holds copies, runs and spills")]
    [InlineData(false)]
    [InlineData(true)]
    public void Bracket_MixedPreImages_ShouldRecoverEveryPage(bool commit)
    {
        // Arrange two pages below the redo point, then three above it.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var shortRow = storage.Insert("before");
        var cold = (PageId)storage.FillPages(1)[0];
        storage.Checkpoint();
        var pages = storage.FillPages(3, owner: 8);
        var warm = (PageId)pages[0];
        var freed = (PageId)pages[1];
        var spilled = (PageId)pages[2];
        storage.PreImageBudget = 31_000; // Three copies and two short encodings fit.
        using var bracket = storage.BeginTransaction();

        // Act
        storage.Update(bracket, warm, 0, "warm");
        storage.Update(bracket, cold, 0, "cold");
        storage.Update(bracket, shortRow.PageId, shortRow.SlotIndex, "after!");
        storage.Delete(bracket, freed, 0);
        var added = storage.Insert(bracket, 9, [42]);
        storage.Update(bracket, spilled, 0, "spill");
        storage.Update(bracket, warm, 0, "done");
        storage.PageManager.FlushAll();

        // Assert the entire live charge, including spare table capacity and array padding.
        var images = bracket.PreImages;
        images.Count.ShouldBe(6);
        foreach (var page in new[] { warm, cold, freed })
        {
            images[(long)page].Copy.ShouldNotBeNull().Length.ShouldBe(Page.Size);
        }
        var runs = images[(long)shortRow.PageId].Runs.ShouldNotBeNull();
        var fresh = images[(long)added.PageId].Runs.ShouldNotBeNull();
        images[(long)spilled].IsSpilled.ShouldBeTrue();
        bracket.SpilledPreImages.ShouldBe(1);
        long charge = 52 + 7 * 60 + 3 * 8216 + ArrayBytes(runs) + ArrayBytes(fresh);
        bracket.PreImageBytes.ShouldBe(charge);
        storage.PreImageBytes.ShouldBe(charge);

        if (commit) { bracket.Commit(); }
        else { bracket.Rollback(); }

        storage.PreImageBytes.ShouldBe(0);
        storage.RetainedPreImageBuffers.ShouldBe(3);
        Verify(storage);
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        Verify(reopened);

        static int ArrayBytes(byte[] bytes) => (24 + bytes.Length + 7) & ~7;

        void Verify(TornStorage result)
        {
            result.Read(shortRow.PageId, shortRow.SlotIndex).ShouldBe(commit ? "after!" : "before");
            result.FreeSpaceMap.IsAllocated(freed).ShouldBe(!commit);
            result.FreeSpaceMap.IsAllocated(added.PageId).ShouldBe(commit);
            if (commit)
            {
                result.Read(warm, 0).ShouldBe("done");
                result.Read(cold, 0).ShouldBe("cold");
                result.Read(spilled, 0).ShouldBe("spill");
                result.ReadBytes(added.PageId, added.SlotIndex).ShouldBe(new byte[] { 42 });
            }
            else
            {
                result.ReadBytes(cold, 0).ShouldAllBe(b => b == 1);
                for (int i = 0; i < pages.Length; i++)
                {
                    result.ReadBytes((PageId)pages[i], 0).ShouldAllBe(b => b == i + 1);
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A refused third append preserves all copies")]
    public void Commit_ThirdPageAppendRefused_ShouldKeepEveryCopyUntilRollback()
    {
        // Arrange a journal reader on the committing thread after the second delta.
        using var storage = TornStorage.Create(consistencyChecks: true);
        var pages = storage.FillPages(3);
        using var bracket = storage.BeginTransaction();
        foreach (long page in pages) { storage.Update(bracket, (PageId)page, 0, "changed"); }
        long start = storage.Log.LastLsn;
        using (var reader = storage.Log.ReadSequential().GetEnumerator())
        {
            storage.CheckpointJournalSize = 1;
            storage.OnCheckpointNeeded = () => storage.OnCheckpointNeeded = () =>
            {
                storage.RetainedPreImageBuffers.ShouldBe(0);
                reader.MoveNext().ShouldBeTrue();
            };

            // Act
            Should.Throw<InvalidOperationException>(bracket.Commit);
            storage.OnCheckpointNeeded = null;
        }

        // Assert that both already stamped pages and the refused page regain their bases.
        storage.Log.LastLsn.ShouldBe(start + 2);
        bracket.IsActive.ShouldBeTrue();
        storage.RetainedPreImageBuffers.ShouldBe(0);
        bracket.Rollback();
        storage.RetainedPreImageBuffers.ShouldBe(3);
        for (int i = 0; i < pages.Length; i++)
        {
            storage.ReadBytes((PageId)pages[i], 0).ShouldAllBe(b => b == i + 1);
        }
        using var next = storage.BeginTransaction();
        foreach (long page in pages) { storage.Update(next, (PageId)page, 0, "retry"); }
        next.Commit();
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        foreach (long page in pages) { reopened.Read((PageId)page, 0).ShouldBe("retry"); }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reentrant rollback preserves the copy")]
    public void Commit_NestedRollback_ShouldRejectSecondCompletion()
    {
        // Arrange
        using var storage = TornStorage.Create();
        var row = storage.Insert("before");
        using var bracket = storage.BeginTransaction();
        storage.Update(bracket, row.PageId, row.SlotIndex, "after!");
        int attempts = 0;
        storage.TransactionCommitting = committing =>
        {
            attempts++;
            Should.Throw<StorageTransactionException>(committing.Rollback);
            storage.RetainedPreImageBuffers.ShouldBe(0);
        };

        // Act
        bracket.Commit();

        // Assert
        attempts.ShouldBe(1);
        storage.RetainedPreImageBuffers.ShouldBe(1);
        storage.Read(row.PageId, row.SlotIndex).ShouldBe("after!");
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - A failed commit releases its copy once")]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_DurabilityFailure_ShouldReleaseOnlyWhenEnded(bool afterAppend)
    {
        // Arrange
        using var storage = TornStorage.Create();
        var row = storage.Insert("before");
        using var bracket = storage.BeginTransaction();
        storage.Update(bracket, row.PageId, row.SlotIndex, "after!");

        // Act
        if (afterAppend)
        {
            storage.JournalFaults.FailNextFlush();
            var error = Should.Throw<StorageOfflineException>(bracket.Commit);
            error.CommitRecordWritten.ShouldBeTrue();
            bracket.IsActive.ShouldBeFalse();
            storage.RetainedPreImageBuffers.ShouldBe(1);
        }
        else
        {
            storage.JournalFaults.RefuseDurableFlush = true;
            Should.Throw<NotSupportedException>(bracket.Commit);
            storage.JournalFaults.RefuseDurableFlush = false;
            bracket.IsActive.ShouldBeTrue();
            storage.RetainedPreImageBuffers.ShouldBe(0);
            bracket.Rollback();
            storage.Read(row.PageId, row.SlotIndex).ShouldBe("before");
        }

        // Assert
        bracket.Dispose();
        storage.RetainedPreImageBuffers.ShouldBe(1);
        storage.PreImageBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reuse captures bytes before the first change")]
    public void RegisterTouch_SuccessiveBrackets_ShouldReuseTheBufferAndReplaceAllBytes()
    {
        // Arrange
        using var storage = TornStorage.Create(consistencyChecks: true);
        var pages = storage.FillPages(2);
        var firstId = (PageId)pages[0];
        var secondId = (PageId)pages[1];
        var original = storage.PageBytes(firstId);
        var other = storage.PageBytes(secondId);

        // Act
        using var first = storage.BeginTransaction();
        storage.Update(first, firstId, 0, "first");
        var copy = first.PreImages[pages[0]].Copy.ShouldNotBeNull();
        copy.ShouldBe(original);
        first.Commit();
        first.Dispose();
        storage.RetainedPreImageBuffers.ShouldBe(1);
        using var second = storage.BeginTransaction();
        storage.Update(second, secondId, 0, "middle");
        storage.Update(second, secondId, 0, "last");

        // Assert no second rental can take this copy while the new bracket holds it.
        var reused = second.PreImages[pages[1]].Copy.ShouldNotBeNull();
        reused.ShouldBeSameAs(copy);
        reused.ShouldBe(other);
        storage.RetainedPreImageBuffers.ShouldBe(0);
        second.Rollback();
        storage.RetainedPreImageBuffers.ShouldBe(1);
        storage.Read(firstId, 0).ShouldBe("first");
        storage.PageBytes(secondId).ShouldBe(other);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Eight writers hold distinct copies")]
    [InlineData(0, 12)]
    [InlineData(128, 2)]
    public async Task Bracket_EightWriters_ShouldNeverShareALiveCopyAsync(int extra, int rounds)
    {
        // Give each writer a different number of pages on independent chains.
        const int writers = 8;
        int count = writers * extra + writers * (writers + 1) / 2;
        using var storage = TornStorage.Create(poolCapacity: count + 32, consistencyChecks: true,
            dataWriteThrough: false, journalWriteThrough: false);
        var pages = new PageId[count];
        using (var setup = storage.BeginTransaction())
        {
            for (int i = 0; i < count; i++)
            {
                pages[i] = storage.Insert(setup, (ulong)(1 + i), [(byte)i, 0]).PageId;
            }
            setup.Commit();
        }
        var active = new StorageTransaction[writers];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var barrier = new Barrier(writers, _ =>
        {
            var copies = active.SelectMany(t => t.PreImages.Values).Select(p => p.Copy);
            copies.Where(c => c is not null).Distinct().Count().ShouldBe(count);
            storage.RetainedPreImageBuffers.ShouldBe(0);
            storage.PreImageBytes.ShouldBe(active.Sum(t => t.PreImageBytes));
        });

        // Act
        await Task.WhenAll(Enumerable.Range(0, writers).Select(writer => DedicatedTestTask.Run(() =>
        {
            int start = writer * extra + writer * (writer + 1) / 2;
            byte committed = 0;
            for (byte version = 1; version <= rounds; version++)
            {
                using var bracket = active[writer] = storage.BeginTransaction();
                for (int i = start; i <= start + extra + writer; i++)
                {
                    storage.Update(bracket, pages[i], 0, new byte[] { (byte)i, version });
                }
                barrier.SignalAndWait(timeout.Token);
                if ((writer + version) % 2 == 0)
                {
                    bracket.Commit();
                    committed = version;
                }
                else { bracket.Rollback(); }
                for (int i = start; i <= start + extra + writer; i++)
                {
                    storage.ReadBytes(pages[i], 0).ShouldBe(new byte[] { (byte)i, committed });
                }
            }
        }, timeout.Token))).WaitAsync(timeout.Token);

        // Assert
        int retained = Math.Min(1024, count);
        storage.RetainedPreImageBuffers.ShouldBe(retained);
        Buffers(storage).Distinct().Count().ShouldBe(retained);
        storage.PreImageBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Two thousand copies share a fixed stack")]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_TwoThousandCopies_ShouldKeepOnlyReservedBuffers(bool fail)
    {
        using var storage = TornStorage.Create(poolCapacity: 2048, journalWriteThrough: false,
            dataWriteThrough: false);
        var pages = new PageId[2000];
        using (var setup = storage.BeginTransaction())
        {
            for (int i = 0; i < pages.Length; i++)
            {
                using var handle = storage.AllocatePageForWrite(setup, PageType.Index);
                pages[i] = handle.Id;
            }
            setup.Commit();
        }

        using var bracket = storage.BeginTransaction();
        storage.OpenPageForWrite(bracket, pages[0]).Dispose();
        var buffers = Buffers(storage);
        buffers.EnsureCapacity(0).ShouldBe(1024);
        for (int i = 1; i < pages.Length; i++)
        {
            storage.OpenPageForWrite(bracket, pages[i]).Dispose();
        }
        var loans = bracket.PreImages.Values.Select(image => image.Copy).ToHashSet();
        loans.Contains(null).ShouldBeFalse();
        loans.Count.ShouldBe(pages.Length);
        if (fail)
        {
            storage.JournalFaults.FailNextFlush();
            var error = Should.Throw<StorageOfflineException>(bracket.Commit);
            error.CommitRecordWritten.ShouldBeTrue();
        }
        else { bracket.Commit(); }

        bracket.IsActive.ShouldBeFalse();
        bracket.PreImages.ShouldBeEmpty();
        storage.PreImageBytes.ShouldBe(0);
        storage.RetainedPreImageBuffers.ShouldBe(1024);
        buffers.EnsureCapacity(0).ShouldBe(1024);
        buffers.Distinct().Count().ShouldBe(1024);
        buffers.All(loans.Contains).ShouldBeTrue();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_preImageBuffers")]
    private static extern ref Stack<byte[]> Buffers(Storage storage);

#if !DEBUG
    [Fact(DisplayName = "Cohesion Test [Storage] - Returning copies allocates nothing")]
    public void ReleasePreImages_Overflow_ShouldAllocateNothing()
    {
        // Isolate the exact return operation used after a failed append or flush.
        // The exception and its stack trace are outside this measurement.
        using var storage = TornStorage.Create();
        var buffers = new Stack<byte[]>(1024);
        var bracket = new StorageTransaction(storage, 1);
        for (int i = 0; i < 2000; i++)
        {
            bracket.RecordPreImage(i, new byte[Page.Size], 0, null, isCopy: true);
        }

        long start = GC.GetAllocatedBytesForCurrentThread();
        bracket.ReleasePreImages(buffers);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        allocated.ShouldBe(0);
        buffers.Count.ShouldBe(1024);
        bracket.PreImages.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A warm bracket allocates less than one page")]
    public void Commit_WarmCopy_ShouldAllocateLessThanAPage()
    {
        // Arrange deferred confirmation to exclude the simulated device's file snapshots.
        using var storage = TornStorage.Create();
        var row = storage.Insert("before");

        // Act
        long allocated = 0;
        for (int i = 0; i < 32; i++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            using var bracket = storage.BeginTransaction();
            storage.Update(bracket, row.PageId, row.SlotIndex, i % 2 == 0 ? "after!" : "before");
            bracket.Commit(awaitDurability: false);
            if (i >= 16)
            {
                allocated = Math.Max(allocated, GC.GetAllocatedBytesForCurrentThread() - start);
            }
        }

        // Assert
        storage.RetainedPreImageBuffers.ShouldBe(1);
        allocated.ShouldBeLessThan(Page.Size);
    }
#endif
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

[Collection(StorageRaceCollection.Name)]
public sealed class RecoveryAnalysisTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery fusion: 1,000 fixed seeds preserve base plans, redo order and recovered bytes")]
    public void Run_SeededInterleavedJournal_ShouldMatchBaseTwoPassPlannerAndRedo()
    {
        for (int seed = 0; seed < 1_000; seed++)
        {
            // Arrange: shared pages, pre/post images, deltas, rollback/reuse, checkpoints,
            // uncommitted FPI after committed delta, and duplicate/decreasing verified LSNs.
            byte[] bytes = RecoveryJournalScenario.Create(seed);
            using var baseMedium = new RecoveryRecordingStream();
            using var fusedMedium = new RecoveryRecordingStream();
            long originalLength = (seed % 9 + 1) * Page.Size;
            baseMedium.SetLength(originalLength);
            fusedMedium.SetLength(originalLength);
            using var baseData = new StorageStream(baseMedium);
            using var fusedData = new StorageStream(fusedMedium);
            using var baseJournal = StorageJournal.Create(new MemoryStream(bytes));
            using var fusedJournal = StorageJournal.Create(new MemoryStream(bytes));

            // Act. Select the original starting point just as a header would. Later
            // checkpoint records model attempts that never published a header.
            baseJournal.EnsureInitialized(redoOffset: 0);
            fusedJournal.EnsureInitialized(redoOffset: 0);
            var expected = BaseStorageRecovery.Plan(baseData, baseJournal);
            var analysis = fusedJournal.ReadRecoveryAnalysis(CancellationToken.None, out _);
            var plans = StorageRecovery.GetPlans(analysis, originalLength, CancellationToken.None);
            var records = baseJournal.ReadSequential().ToArray();
            var actual = plans.Select(entry => (entry.Key, entry.Value.LastLsn, entry.Value.Committed)).OrderBy(entry => entry.Key);

            // Assert: classification, last applicable record, committed-page flag and exclusions.
            analysis.MaxSequence.ShouldBe(expected.MaxSequence, $"seed {seed}");
            analysis.CheckpointLsn.ShouldBe(expected.CheckpointLsn, $"seed {seed}");
            analysis.Committed.Order().ShouldBe(expected.Committed.Order(), $"seed {seed}");
            actual.ShouldBe(expected.Pages.Select(entry => (entry.Key, entry.Value.LastLsn, entry.Value.Committed))
                .OrderBy(entry => entry.Key), $"seed {seed}");

            var counts = records.Where(record => BaseStorageRecovery.IsPageRecord(record.Type)
                && expected.Pages.ContainsKey(record.PageId)
                && (record.Type == JournalRecordType.FullPageImage || expected.Committed.Contains(record.TransactionSequence)))
                .CountBy(record => (long)record.PageId).OrderBy(pair => pair.Key);
            plans.Select(entry => KeyValuePair.Create(entry.Key, entry.Value.RecordCount))
                .OrderBy(pair => pair.Key).ShouldBe(counts, $"seed {seed}");
            var summary = fusedJournal.GetRecoverySummary();
            summary.Sequences.Order().ShouldBe(records.Where(record => record.Type != JournalRecordType.Checkpoint)
                .Select(record => record.TransactionSequence).Where(sequence => sequence > 0).Distinct().Order(), $"seed {seed}");
            summary.CommittedSequences.Order().ShouldBe(expected.Committed.Order(), $"seed {seed}");

            // Act: compare the original redo as well, including its bounded cache retirements.
            int capacity = seed % 4 + 1;
            var baseResult = BaseStorageRecovery.Run(baseData, baseJournal, false, capacity);
            using var replayJournal = StorageJournal.Create(new MemoryStream(bytes));
            using var staged = new StorageRecoveryBuffer(capacity);
            replayJournal.EnsureInitialized(staged: staged, redoOffset: 0);
            var fusedResult = StorageRecovery.Run(fusedData, replayJournal, false, capacity, staged: staged);

            // Assert: intermediate page writes in order, their complete checksums, and final bytes.
            fusedResult.MaxSequence.ShouldBe(baseResult.MaxSequence, $"seed {seed}");
            fusedResult.CheckpointLsn.ShouldBe(baseResult.CheckpointLsn, $"seed {seed}");
            fusedResult.RebuiltPages.Order().ShouldBe(baseResult.RebuiltPages.Order(), $"seed {seed}");
            fusedMedium.Writes.ShouldBe(baseMedium.Writes, $"seed {seed}");
            fusedMedium.ToArray().ShouldBe(baseMedium.ToArray(), $"seed {seed}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery: grouped writes match ordered replay across one and two page ranges")]
    public void Run_SeededOrderedJournal_ShouldMatchBaseDataFile()
    {
        for (int seed = 0; seed < 1_000; seed++)
        {
            // Arrange
            byte[] bytes = RecoveryJournalScenario.Create(seed, ordered: true);
            int capacity = seed % 2 == 0 ? 5 : 10;
            using var expected = new RecoveryRecordingStream();
            using var actual = new RecoveryRecordingStream();
            var original = new byte[(seed % 9 + 1) * Page.Size];
            new Random(seed).NextBytes(original);
            expected.Write(original);
            actual.Write(original);
            using var baseData = new StorageStream(expected);
            using var data = new StorageStream(actual);
            using var baseJournal = StorageJournal.Create(new MemoryStream(bytes));
            using var journal = StorageJournal.Create(new MemoryStream(bytes));
            using var staged = new StorageRecoveryBuffer(capacity);

            // Act
            baseJournal.EnsureInitialized(redoOffset: 0);
            var baseline = BaseStorageRecovery.Run(baseData, baseJournal, false, capacity);
            journal.EnsureInitialized(staged: staged, redoOffset: 0);
            var recovered = StorageRecovery.Run(data, journal, false, capacity, staged: staged);

            // Assert
            recovered.RebuiltPages.Order().ShouldBe(baseline.RebuiltPages.Order(), $"seed {seed}");
            actual.ToArray().ShouldBe(expected.ToArray(), $"seed {seed}");
            actual.Writes.Count.ShouldBeLessThan(expected.Writes.Count, $"seed {seed}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Recovery: large images cross pooled blocks and a third range uses ordered replay")]
    [InlineData(70)]
    [InlineData(71)]
    public void Run_LargeImagesAcrossBlocks_ShouldMatchBaseDataFile(int pages)
    {
        // Arrange
        const int capacity = 35;
        using var medium = new MemoryStream();
        using (var writer = StorageJournal.Create(medium, leaveOpen: true))
        {
            var random = new Random(1669);
            var image = new byte[Page.Size];
            for (long id = pages; id > 0; id--)
            {
                random.NextBytes(image.AsSpan(Page.HeaderSize, 7_000));
                writer.AppendPageImage(1, (PageId)id, JournalRecordType.FullPageImage, image);
            }
            writer.AppendCommit(1);
        }
        using var expected = new RecoveryRecordingStream();
        using var actual = new RecoveryRecordingStream();
        using var baseData = new StorageStream(expected);
        using var data = new StorageStream(actual);
        using var baseJournal = StorageJournal.Create(new MemoryStream(medium.ToArray()));
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        using var staged = new StorageRecoveryBuffer(capacity);

        // Act
        BaseStorageRecovery.Run(baseData, baseJournal, false, capacity);
        journal.EnsureInitialized(staged: staged, redoOffset: 0);
        StorageRecovery.Run(data, journal, false, capacity, staged: staged);

        // Assert
        actual.ToArray().ShouldBe(expected.ToArray());
        if (pages > 2 * capacity) { actual.Writes.ShouldBe(expected.Writes); }
        else { actual.Writes.Count.ShouldBeLessThan(expected.Writes.Count); }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery: a replacement journal with matching counts discards the original pages")]
    public void Run_CheckpointReplacesStagedHistory_ShouldUseReplacementImage()
    {
        // Arrange
        using var medium = new MemoryStream();
        var image = new byte[Page.Size];
        using (var writer = StorageJournal.Create(medium, leaveOpen: true))
        {
            image[500] = 1;
            writer.AppendPageImage(1, (PageId)1L, JournalRecordType.FullPageImage, image);
            writer.AppendCommit(1);
        }
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        using var data = StorageStream.FromInMemory();
        using var staged = new StorageRecoveryBuffer(1);
        journal.EnsureInitialized(staged: staged, redoOffset: 0);
        journal.Checkpoint([], forceDurable: false);
        image[500] = 2;
        journal.AppendPageImage(2, (PageId)1L, JournalRecordType.FullPageImage, image);
        journal.AppendCommit(2);

        // Act
        StorageRecovery.Run(data, journal, false, cacheCapacity: 1, staged: staged);

        // Assert
        data.ReadPage((PageId)1L, image);
        image[500].ShouldBe((byte)2);
        journal.GetRecoverySummary().CommittedSequences.ShouldBe([2L]);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Recovery: an unproven final change is excluded from both page ranges")]
    [InlineData(1)]
    [InlineData(2)]
    public void Run_UncommittedLastChange_ShouldDiscardProvisionalBytes(int page)
    {
        // Arrange
        using var medium = new MemoryStream();
        using (var writer = StorageJournal.Create(medium, leaveOpen: true))
        {
            var image = new byte[Page.Size];
            for (int id = 1; id <= 2; id++)
            {
                image[500] = (byte)id;
                writer.AppendPageImage(1, (PageId)(long)id, JournalRecordType.FullPageImage, image);
            }
            writer.AppendCommit(1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(Page.LsnFieldOffset), page);
            image[500] = 99;
            writer.AppendPageImage(2, (PageId)(long)page, JournalRecordType.CommittedPageImage, image);
        }
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        using var data = StorageStream.FromInMemory();
        using var staged = new StorageRecoveryBuffer(1);

        // Act
        journal.EnsureInitialized(staged: staged, redoOffset: 0);
        StorageRecovery.Run(data, journal, false, cacheCapacity: 1, staged: staged);

        // Assert
        var bytes = new byte[Page.Size];
        data.ReadPage((PageId)(long)page, bytes);
        bytes[500].ShouldBe((byte)page);
        PageChecksum.Verify(bytes, (PageId)(long)page);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery analysis: thousands of rolled-back writers recycle bounded pending page dictionaries")]
    public void ReadRecoveryAnalysis_ManyRolledBackWriters_ShouldRecyclePendingPages()
    {
        // Arrange: 131,072 distinct pending pages, none requiring a surviving page plan.
        using var medium = new MemoryStream();
        using (var writer = StorageJournal.Create(medium, leaveOpen: true))
        {
            for (int sequence = 1; sequence <= 4_096; sequence++)
            {
                for (int page = 1; page <= 32; page++)
                {
                    writer.AppendPageRecord(sequence, (PageId)(long)(sequence * 32 + page), JournalRecordType.PageDelta, [], out _);
                }
                writer.AppendRollback(sequence);
            }
            writer.Flush();
        }
        byte[] bytes = medium.ToArray();
        long allocated = long.MaxValue;
        StorageRecoveryAnalysis? analysis = null;

        // Act: warm the reader/pool, then keep the minimum to exclude GC context retirement.
        for (int round = 0; round < 4; round++)
        {
            using var journal = StorageJournal.Create(new MemoryStream(bytes));
            long before = GC.GetAllocatedBytesForCurrentThread();
            analysis = journal.ReadRecoveryAnalysis(CancellationToken.None, out _);
            if (round > 0)
            {
                allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            }
        }

        // Assert: only rollback sequence identities and one reusable 32-page dictionary are needed.
        // Retaining pending pages, or allocating a new dictionary per writer, costs many MiB.
        analysis!.MaxSequence.ShouldBe(4_096);
        analysis.Pages.ShouldBeEmpty();
        analysis.Committed.ShouldBeEmpty();
        allocated.ShouldBeLessThan(1_048_576, $"{allocated} bytes for 4,096 rolled-back writers");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery analysis: consuming the cached plan releases it and the next analysis verifies CRCs")]
    public void ReadRecoveryAnalysis_ConsumedPlan_ShouldRescanOnNextUse()
    {
        // Arrange
        using var medium = new MemoryStream();
        using (var writer = StorageJournal.Create(medium, leaveOpen: true))
        {
            writer.AppendPageRecord(1, (PageId)1L, JournalRecordType.FullPageImage, [], out _);
            writer.AppendCommit(1);
            writer.Flush();
        }
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.LastLsn.ShouldBe(2);
        var first = journal.ReadRecoveryAnalysis(CancellationToken.None, out _);
        medium.GetBuffer()[StorageJournalPieces.HeaderSize + 37] ^= 0xFF;

        // Act
        var next = journal.ReadRecoveryAnalysis(CancellationToken.None, out _);

        // Assert
        first.Pages.ShouldHaveSingleItem();
        next.ShouldNotBeSameAs(first);
        next.Pages.ShouldBeEmpty();
        next.Committed.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal readers: later scans always verify previously read frames")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ReadSequential_PreviouslyVerifiedFrameDamaged_ShouldStopAtCorruption(int reader)
    {
        // Arrange
        using var medium = new MemoryStream();
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.AppendCommit(1);
        journal.AppendCommit(2);
        journal.ReadSequentialBorrowed().Count().ShouldBe(2);
        medium.GetBuffer()[(int)medium.Length - 1] ^= 0xFF;

        // Act
        var records = reader switch
        {
            0 => journal.ReadSequential().ToArray(),
            1 => journal.ReadSequentialBorrowed().ToArray(),
            _ => journal.ReadAll().ToArray(),
        };

        // Assert
        records.ShouldHaveSingleItem().TransactionSequence.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery CRC trust: only one immediate replay on the same instance reuses the prefix")]
    public void ReadRecoveryRecords_SingleUseToken_ShouldVerifyEveryOtherRead()
    {
        // Arrange: corrupt only the stored CRC after analysis to observe exactly which read trusts.
        using var medium = new MemoryStream();
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.AppendCommit(1);
        journal.ReadRecoveryAnalysis(CancellationToken.None, out var token);
        medium.GetBuffer()[(int)medium.Length - 1] ^= 0xFF;
        using var other = StorageJournal.Create(new MemoryStream(medium.ToArray()));

        // Act / Assert
        other.ReadRecoveryRecords(token).ShouldBeEmpty();
        journal.ReadRecoveryRecords(token).Count().ShouldBe(1);
        journal.ReadRecoveryRecords(token).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Recovery CRC trust: a kept token lasts until a pass stops early or the journal grows")]
    [InlineData("complete", 2)]
    [InlineData("stopped", 1)]
    [InlineData("append", 1)]
    public void ReadRecoveryRecords_KeptToken_ShouldLastWhileEveryPassIsComplete(string between, int expected)
    {
        // Arrange
        using var medium = new MemoryStream();
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.AppendCommit(1);
        journal.AppendCommit(2);
        journal.ReadRecoveryAnalysis(CancellationToken.None, out var token);
        int end = (int)medium.Length;
        journal.ReadRecoveryRecords(token, keepToken: true).Count().ShouldBe(2);
        if (between == "complete") { journal.ReadRecoveryRecords(token, keepToken: true).Count().ShouldBe(2); }
        else if (between == "stopped") { journal.ReadRecoveryRecords(token, keepToken: true).First().TransactionSequence.ShouldBe(1); }
        else
        {
            journal.AppendCommit(3);
            journal.Flush();
        }

        // Act: only a pass that verifies notices the damaged checksum of the second record.
        medium.GetBuffer()[end - 1] ^= 0xFF;
        int records = journal.ReadRecoveryRecords(token).Count();

        // Assert
        records.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Recovery CRC trust: an intervening sequential or point read revokes replay trust")]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadRecoveryRecords_InterveningRead_ShouldInvalidateToken(bool pointRead)
    {
        // Arrange
        using var medium = new MemoryStream();
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.AppendPageRecord(1, (PageId)1L, JournalRecordType.FullPageImage, [], out var location);
        journal.AppendCommit(1);
        journal.ReadRecoveryAnalysis(CancellationToken.None, out var token);
        if (pointRead)
        {
            journal.ReadPageRecord(location, new byte[PageImageCodec.MaximumPayloadLength]).ShouldBe(0);
        }
        else
        {
            journal.ReadAll().Count.ShouldBe(2);
        }
        medium.GetBuffer()[StorageJournalPieces.HeaderSize + 37] ^= 0xFF;

        // Act / Assert
        journal.ReadRecoveryRecords(token).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Recovery CRC trust: reading the summary revokes a pending replay token")]
    public void ReadRecoveryRecords_InterveningSummary_ShouldInvalidateToken()
    {
        // Arrange
        using var medium = new MemoryStream();
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.AppendCommit(1);
        journal.ReadRecoveryAnalysis(CancellationToken.None, out var token);

        // Act
        var snapshot = journal.GetRecoverySummary();
        medium.GetBuffer()[(int)medium.Length - 1] ^= 1;

        // Assert
        snapshot.CommittedSequences.ShouldContain(1L);
        journal.ReadRecoveryRecords(token).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Checkpoint drain: a failing provider invalidates cached plans and replay trust before changing bytes")]
    [InlineData(false)]
    [InlineData(true)]
    public void Checkpoint_DrainChangesBytesThenFails_ShouldDiscardAnalysisAndTrust(bool consumeAnalysis)
    {
        // Arrange: initialize an existing journal, leaving its cached plan unconsumed or
        // preparing the single-use replay token. Neither writes nor reads intervene.
        using var medium = new RecoveryCheckpointStream();
        using (var writer = StorageJournal.Create(medium, leaveOpen: true))
        {
            writer.AppendCommit(1);
            writer.Flush();
        }
        using var journal = StorageJournal.Create(medium, leaveOpen: true);
        journal.LastLsn.ShouldBe(1);
        object token = new();
        if (consumeAnalysis)
        {
            journal.ReadRecoveryAnalysis(CancellationToken.None, out token);
        }
        medium.FailCheckpoint = true;

        // Act
        var failure = Should.Throw<StorageOfflineException>(() => journal.Checkpoint([], forceDurable: false));

        // Assert: the offline reader must observe the damage, even at unchanged offsets/length.
        failure.InnerException.ShouldBeOfType<IOException>();
        if (consumeAnalysis)
        {
            journal.ReadRecoveryRecords(token).ShouldBeEmpty();
        }
        else
        {
            journal.ReadRecoveryAnalysis(CancellationToken.None, out _).Committed.ShouldBeEmpty();
        }
    }
}

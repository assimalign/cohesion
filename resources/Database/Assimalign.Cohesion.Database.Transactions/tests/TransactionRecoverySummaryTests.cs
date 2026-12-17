using System;
using System.IO;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public sealed class TransactionRecoverySummaryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: seeded crash journals match the original classifier without another read")]
    public void Analyze_SeededCrashJournals_ShouldMatchOriginalPlan()
    {
        // Arrange
        using var source = new UndoTestStorage();
        source.Checkpoint([7, 31, 79]);
        var data = source.Capture().Data;
        for (int seed = 0; seed < 1_000; seed++)
        {
            byte[] bytes = CreateJournal(seed);
            using var oracle = StorageJournal.Create(new MemoryStream(bytes));
            using var storage = new RecoveryTestStorage(data, bytes, readOnly: seed % 2 == 0);
            var anchor = storage.CheckpointActiveTransactions;
            int reads = storage.JournalReads;

            // Act
            var expected = BaseTransactionRecovery.Analyze(oracle, anchor);
            var actual = TransactionRecovery.Analyze(storage.Log, anchor);

            // Assert
            actual.Committed.OrderBy(item => item.Value).ShouldBe(expected.Committed.OrderBy(item => item.Value), $"seed {seed}");
            actual.Aborted.OrderBy(item => item.Value).ShouldBe(expected.Aborted.OrderBy(item => item.Value), $"seed {seed}");
            actual.MaxSequence.ShouldBe(expected.MaxSequence, $"seed {seed}");
            storage.JournalReads.ShouldBe(reads, $"seed {seed}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: format gates and scrub share the physical recovery snapshot")]
    [InlineData(false)]
    [InlineData(true)]
    public void Analyze_RecoveredPages_ShouldUseVerifiedSnapshotTwice(bool readOnly)
    {
        // Arrange
        using var source = new UndoTestStorage();
        source.Checkpoint([41, 42]);
        using (var transaction = source.BeginTransaction())
        {
            source.Insert(transaction, [1, 2, 3]);
            transaction.Commit();
        }
        source.Log.AppendCommit(41);
        source.Log.AppendBegin(43);
        source.Log.Flush();
        var image = source.Capture();
        using var storage = new RecoveryTestStorage(image.Data, image.Journal, readOnly);
        int reads = storage.JournalReads;

        // Act
        var first = TransactionRecovery.Analyze(storage.Log, storage.CheckpointActiveTransactions);
        var second = TransactionRecovery.Analyze(storage.Log, storage.CheckpointActiveTransactions);

        // Assert
        if (!readOnly) { reads.ShouldBe(1); }
        storage.JournalReads.ShouldBe(reads);
        first.Committed.ShouldContain(new TransactionSequence(41));
        first.Aborted.ShouldBe(second.Aborted);
        second.Aborted.ShouldContain(new TransactionSequence(42));
        second.Aborted.ShouldContain(new TransactionSequence(43));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: an automatic checkpoint replaces the recovered extent")]
    public void Analyze_AutomaticCheckpoint_ShouldClassifyOnlyReplacement()
    {
        // Arrange
        using var source = new UndoTestStorage();
        source.Log.AppendCommit(1);
        source.Log.AppendBegin(2);
        source.Log.Flush();
        var image = source.Capture();
        using var storage = new RecoveryTestStorage(image.Data, image.Journal, readOnly: false, checkpointOnOpen: true);

        // Act
        var actual = TransactionRecovery.Analyze(storage.Log, storage.CheckpointActiveTransactions);

        // Assert
        actual.Aborted.ShouldBeEmpty();
        actual.Committed.ShouldBeEmpty();
        actual.MaxSequence.ShouldBe(TransactionSequence.None);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: append after a torn commit drains the replacement and leaves the snapshot immutable")]
    public void Analyze_AppendAfterTornCommit_ShouldRefreshOnlyLivePlan()
    {
        // Arrange
        using var source = new UndoTestStorage();
        source.Log.AppendBegin(17);
        source.Log.AppendCommit(17);
        int lastChecksumByte = checked((int)source.Log.Length - 1);
        source.Log.AppendCommit(99);
        source.Log.Flush();
        var image = source.Capture();
        image.Journal[lastChecksumByte] ^= 1;
        using var storage = new RecoveryTestStorage(image.Data, image.Journal, readOnly: false);

        // Act
        var snapshot = storage.Log.GetRecoverySummary();
        storage.Log.AppendCommit(23);
        var actual = TransactionRecovery.Analyze(storage.Log);

        // Assert
        snapshot.Sequences.ShouldBe([17L]);
        snapshot.CommittedSequences.ShouldBeEmpty();
        actual.Aborted.ShouldBe([new TransactionSequence(17)]);
        actual.Committed.ShouldBe([new TransactionSequence(23)]);
        actual.MaxSequence.ShouldBe(new TransactionSequence(23));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: cancellation is checked on a cached summary and while enumerating anchors")]
    public void Analyze_CanceledDuringAnchorRead_ShouldThrowBeforeReturningCachedPlan()
    {
        // Arrange
        using var journal = StorageJournal.Create(new MemoryStream());
        using var cancellation = new CancellationTokenSource();
        _ = journal.GetRecoverySummary();
        var anchor = new long[] { 1, 2 }.Select(sequence =>
        {
            cancellation.Cancel();
            return sequence;
        });

        // Act and assert
        Should.Throw<OperationCanceledException>(() => TransactionRecovery.Analyze(journal, anchor, cancellation.Token));
        Should.Throw<OperationCanceledException>(() => journal.GetRecoverySummary(cancellation.Token));
    }

    private static byte[] CreateJournal(int seed)
    {
        if (seed % 17 == 0) { return []; }
        var random = new Random(seed);
        using var stream = new MemoryStream();
        using (var writer = StorageJournal.Create(new SimulatedDurableFileHandle(stream), leaveOpen: true))
        {
            writer.Checkpoint([5, 7, 83, 0, -9, 5]);
            writer.AppendCommit(7);
            writer.AppendBegin(11);
            writer.AppendRollback(11);
            writer.AppendOperation(53, [1, 2, 3]);
            writer.AppendPageImage(55, default, JournalRecordType.FullPageImage, new byte[8192]);
            for (int i = 0; i < 30; i++)
            {
                long sequence = random.Next(-2, 41);
                switch (random.Next(4))
                {
                    case 0: writer.AppendBegin(sequence); break;
                    case 1: writer.AppendCommit(sequence); break;
                    case 2: writer.AppendRollback(sequence); break;
                    default: writer.AppendOperation(sequence, [9]); break;
                }
            }
            writer.AppendBegin(61);
            writer.AppendBegin(62);
            writer.AppendCommit(62);
            writer.Flush();
        }
        var bytes = stream.ToArray();
        if (seed % 5 == 0)
        {
            // A second checkpoint list in the verified prefix must not displace the first.
            using var earlier = new MemoryStream();
            using (var writer = StorageJournal.Create(new SimulatedDurableFileHandle(earlier), leaveOpen: true))
            {
                writer.Checkpoint([7, 101]);
            }
            bytes = [.. earlier.ToArray(), .. bytes];
        }
        if (seed % 3 == 1) { Array.Resize(ref bytes, bytes.Length - random.Next(1, 39)); }
        if (seed % 3 == 2) { bytes[^1] ^= 1; }
        return bytes;
    }
}

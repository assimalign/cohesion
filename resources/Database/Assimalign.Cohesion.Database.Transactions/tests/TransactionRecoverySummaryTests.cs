using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public sealed class TransactionRecoverySummaryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: seeded crash journals match the original classifier without another read")]
    public void Analyze_SeededCrashJournals_ShouldMatchOriginalPlan()
    {
        // Arrange
        for (int seed = 0; seed < 1_000; seed++)
        {
            var (data, bytes) = CreateJournal(seed);
            using var oracle = new RecoveryTestStorage(data, bytes, readOnly: true);
            using var storage = new RecoveryTestStorage(data, bytes, readOnly: seed % 2 == 0);
            int reads = storage.JournalReads;

            // Act
            var expected = BaseTransactionRecovery.Analyze(oracle.Log);
            var actual = TransactionRecovery.Analyze(storage.Log);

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
        var first = TransactionRecovery.Analyze(storage.Log);
        var second = TransactionRecovery.Analyze(storage.Log);

        // Assert
        if (!readOnly) { reads.ShouldBe(2); } // One piece header and one scan of its frames.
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
        var actual = TransactionRecovery.Analyze(storage.Log);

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
        int lastChecksumByte = checked(512 + (int)source.Log.Length - 1);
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

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Analyze: cancellation is checked on a cached summary including checkpoint writers")]
    public void Analyze_CanceledBeforeClassification_ShouldThrowBeforeReturningCachedPlan()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        storage.Checkpoint([1, 2]);
        var journal = storage.Log;
        using var cancellation = new CancellationTokenSource();
        journal.GetRecoverySummary().Sequences.Order().ShouldBe([1L, 2L]);

        // Act and assert
        cancellation.Cancel();
        Should.Throw<OperationCanceledException>(() => TransactionRecovery.Analyze(journal, cancellation.Token));
        Should.Throw<OperationCanceledException>(() => journal.GetRecoverySummary(cancellation.Token));
    }

    private static (byte[] Data, byte[] Journal) CreateJournal(int seed)
    {
        using var source = new UndoTestStorage();
        if (seed % 17 == 0) { return source.Capture(); }
        var random = new Random(seed);
        source.Checkpoint([5, 7, 83, 0, -9, 5]);
        var writer = source.Log;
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
        // An unpublished BEGIN in the verified prefix cannot replace the
        // original writer list. Only the header knows which checkpoint ended.
        if (seed % 5 == 0) { _ = source.BeginCheckpoint([7, 101]); }
        writer.AppendBegin(61);
        writer.AppendBegin(62);
        writer.AppendCommit(62);
        writer.Flush();
        var (data, bytes) = source.Capture();
        int end = checked(512 + (int)writer.Length);
        if (seed % 3 == 1) { Array.Resize(ref bytes, end - random.Next(1, 39)); }
        if (seed % 3 == 2) { bytes[end - 1] ^= 1; }
        return (data, bytes);
    }
}

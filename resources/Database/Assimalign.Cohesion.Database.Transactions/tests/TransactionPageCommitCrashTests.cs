using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;
using Image = (byte[] Data, byte[] Journal);

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Lose power across a page commit, including the checkpoint that retires its record.
/// A definition shares a physical page with a stamped row. Replacing the definition also
/// replaces a whole chain on different pages. Only the row belongs to logical undo.
/// </summary>
public sealed class TransactionPageCommitCrashTests
{
    private const ulong oldOwner = 1;
    private const ulong newOwner = 2;
    private static readonly byte[] _oldDefinition = Record(1, 3000);
    private static readonly byte[] _newDefinition = Record(2, 3000);
    private static readonly byte[] _oldChain = Record(3, 7500);
    private static readonly byte[] _newChain = Record(4, 7500);

    [Theory(DisplayName = "Cohesion Test [Transactions] - Page commit survives every torn write " +
        "and flush with all its rows or none")]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public async Task CommitAsync_CrashAtEveryWriteAndFlush_ShouldRecoverOneOutcomeAsync(
        bool rows, bool checkpointBefore, bool overlap, bool fail)
    {
        // Arrange. The worker stops in the data sync of WRITE, before END can publish.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        bool stop = false;
        var trace = new PageCommitCrashTrace(flushed: (file, durable) =>
        {
            if (stop && file == "data" && durable)
            {
                stop = false;
                entered.Set();
                resume.Wait(guard.Token);
            }
        });
        using var storage = trace.Open(reopen: false);
        ulong definition;
        using (var seed = storage.BeginTransaction())
        {
            var (page, slot) = storage.Insert(seed, _oldDefinition);
            definition = UndoTestStorage.Pack(page, slot);
            storage.Insert(seed, _oldChain, oldOwner);
            seed.Commit();
        }
        storage.Checkpoint();
        int first = trace.Count;
        await using var coordinator = new TransactionCoordinator(
            storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, guard.Token);
        byte[]? row = rows ? Record(5, 1000) : null;
        if (row is not null)
        {
            RecordVersionStamp.WriteWriter(row, writer.Sequence);
            var changed = await coordinator.ApplyStatementAsync(writer, bracket =>
            {
                var (page, slot) = storage.Insert(bracket, row);
                coordinator.VersionStore.RecordCreated(writer.Sequence, page, slot);
                return page;
            }, guard.Token);
            changed.ShouldBe(UndoTestStorage.Unpack(definition).Page);
        }
        if (checkpointBefore) { coordinator.Checkpoint(guard.Token); }

        long[]? captured = null;
        Image? beforeUndo = null;
        coordinator.BeforeCheckpoint = writers =>
        {
            captured = writers;
            if (fail)
            {
                // Force the bracket rollback before the manager can undo even one row.
                storage.Log.Flush(forceDurable: true);
                beforeUndo = trace.Capture();
            }
        };
        stop = overlap;
        var checkpoint = overlap ? DedicatedTestTask.Run(
            () => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token)) : null;
        int beforeRecord = 0;
        bool published = false;
        void Write(StorageTransaction bracket)
        {
            storage.Update(bracket, definition, _newDefinition);
            storage.FreeOwnerPages(bracket, oldOwner).ShouldBe(1);
            storage.Insert(bracket, _newChain, newOwner);
            if (!overlap)
            {
                // Steal all changes before the bracket resolves. Request the next BEGIN
                // on the commit's own release, before it can wait for confirmation.
                storage.PageManager.FlushAll();
                storage.CheckpointJournalSize = 1;
            }
            beforeRecord = trace.Count;
            if (fail) { throw new IOException(); }
        }

        // Act
        int ended;
        Image afterEnd;
        try
        {
            if (overlap) { entered.Wait(guard.Token); }
            var commit = coordinator.CommitAsync(
                writer, Write, () => published = true, guard.Token);
            if (fail)
            {
                var error = await Should.ThrowAsync<TransactionAbortedException>(commit.AsTask());
                error.InnerException.ShouldBeOfType<IOException>();
            }
            else { await commit; }
            ended = trace.Count;
            afterEnd = trace.Capture();
        }
        finally
        {
            resume.Set();
            if (checkpoint is not null)
            {
                (await checkpoint.WaitAsync(guard.Token)).ShouldBeTrue();
            }
        }

        // Assert the writer list at BEGIN, then finish WRITE and END. The crash images
        // include both choices of header slot, on either side of commit confirmation.
        beforeRecord.ShouldBeGreaterThan(first);
        published.ShouldBe(!fail);
        captured.ShouldNotBeNull();
        if (overlap || fail) { captured.ShouldBe([(long)writer.Sequence.Value]); }
        else { captured.ShouldBeEmpty(); }
        coordinator.BeforeCheckpoint = null;
        storage.CheckpointJournalSize = 0;
        coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token).ShouldBeTrue();
        trace.Count.ShouldBeGreaterThan(ended);
        foreach (var (index, at, disk) in trace.Crashes(first))
        {
            // Only an interrupted commit can go either way. The verified journal prefix
            // decides that case. Once an END can retire the commit, require the new state.
            bool? expected = fail || index < beforeRecord ? false : index >= ended ? true : null;
            await ReopenAsync(disk, writer.Sequence, row, expected, at, CancellationToken.None);
        }

        if (rows && !checkpointBefore && !overlap)
        {
            // Interrupt redo, the scrub and its completion checkpoint at every I/O for
            // both a confirmed writer and a writer with a durable rollback and live row.
            if (fail) { beforeUndo.HasValue.ShouldBeTrue(); }
            var second = new PageCommitCrashTrace(beforeUndo ?? afterEnd);
            using var reopened = second.Open(reopen: true);
            second.Count.ShouldBeGreaterThan(0);
            if (fail)
            {
                reopened.Log.ReadAll().ShouldContain(record =>
                    record.TransactionSequence == (long)writer.Sequence.Value &&
                    record.Type == JournalRecordType.RollbackTransaction);
                CheckRecords(reopened, 0, _oldDefinition, row);
            }
            await RecoverAsync(reopened, writer.Sequence, row, !fail, CancellationToken.None);
            foreach (var (_, at, disk) in second.Crashes())
            {
                await ReopenAsync(disk, writer.Sequence, row, !fail, $"during recovery {at}",
                    CancellationToken.None);
            }
        }
    }

    private static async Task ReopenAsync(Image disk, TransactionSequence writer, byte[]? row,
        bool? expected, string at, CancellationToken cancellationToken = default)
    {
        try
        {
            using var reopened = new UndoTestStorage(image: disk, poolCapacity: 8);
            await RecoverAsync(reopened, writer, row, expected, cancellationToken);
        }
        catch (Exception error)
        {
            // An open failure needs the exact crash point just as much as a failed assertion.
            throw new ShouldAssertException(at, error);
        }
    }

    private static async Task RecoverAsync(UndoTestStorage storage, TransactionSequence writer,
        byte[]? row, bool? expected, CancellationToken cancellationToken = default)
    {
        await using var coordinator = new TransactionCoordinator(
            storage, storage.Log, storage.Records);
        bool committed = expected ?? BaseTransactionRecovery
            .Analyze(storage.Log, cancellationToken).Committed.Contains(writer);
        var plan = coordinator.AnalyzeAndScrub(cancellationToken);
        if (committed) { plan.Aborted.ShouldNotContain(writer); }
        else { plan.Committed.ShouldNotContain(writer); }
        coordinator.CompleteRecovery(cancellationToken);
        CheckRecords(storage, 0, committed ? _newDefinition : _oldDefinition,
            committed ? row : null);
        CheckRecords(storage, committed ? newOwner : oldOwner, committed ? _newChain : _oldChain);
        storage.GetOwnerPageCount(committed ? oldOwner : newOwner).ShouldBe(0);
    }

    private static void CheckRecords(UndoTestStorage storage, ulong owner, byte[] record,
        byte[]? row = null)
    {
        storage.GetOwnerPageCount(owner).ShouldBe(1);
        using var scan = storage.GetUnitIterator(owner);
        scan.MoveNext().ShouldBeTrue();
        scan.Current.Data.Span.SequenceEqual(record).ShouldBeTrue();
        if (row is not null)
        {
            scan.MoveNext().ShouldBeTrue();
            scan.Current.Data.Span.SequenceEqual(row).ShouldBeTrue();
        }
        scan.MoveNext().ShouldBeFalse();
    }

    private static byte[] Record(byte value, int size)
    {
        var record = new byte[RecordVersionStamp.HeaderSize + size];
        record.AsSpan(RecordVersionStamp.HeaderSize).Fill(value);
        return record;
    }
}

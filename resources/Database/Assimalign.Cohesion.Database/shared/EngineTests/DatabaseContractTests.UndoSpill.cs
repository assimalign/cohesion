using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from RootNamespace because every engine runs this contract with its own statements.
namespace Assimalign.Cohesion.Database.Tests;

// Transactions whose undo is many times its memory limit (#2167). A model writes in parts, each a
// pure function of the seed and the part's number: parts 0 and 4 stay below the memory limit, and
// the others record several times as much. Its state is what queries and indexes answer.
public sealed partial class DatabaseContractTests
{
    private const int undoMemory = 64 * 1024;

    [Theory(DisplayName = "Cohesion Test [Database] - Undo spill: a transaction of many times the memory ends as its twin and reopens so")]
    [InlineData("commit", 5)]
    [InlineData("savepoint", 6)]
    [InlineData("rollback", 7)]
    public async Task UndoSpill_ManyTimesTheMemory_ShouldMatchTwin(string end, int seed)
    {
        // Arrange: the twin keeps its undo in memory and runs only the work that lasts.
        await using var twin = await CreateBuilder().BuildAsync();
        var expected = await twin.CreateDatabaseAsync("undo");
        await using var kept = await expected.CreateSessionAsync();
        await PrepareUndoAsync(kept);
        await using (var transaction = await kept.BeginTransactionAsync())
        {
            foreach (int part in end switch { "commit" => new[] { 0, 1, 3 }, "savepoint" => [0, 4], _ => [] })
            { await WriteUndoAsync(kept, seed, part); }
            await transaction.CommitAsync();
        }
        string lasting = await ReadUndoAsync(kept);
        using var root = new SpillRoot(undoFolder);

        // Act
        string actual;
        await using (var engine = await CreateSpillBuilder(root).BuildAsync())
        {
            var database = await engine.CreateDatabaseAsync("undo");
            await using var session = await database.CreateSessionAsync();
            await PrepareUndoAsync(session);
            await using (var transaction = await session.BeginTransactionAsync())
            {
                await WriteUndoAsync(session, seed, 0);
                root.CountFiles().ShouldBe(0);
                var early = await SetUndoSavepointAsync(database, session, "early");
                await WriteUndoAsync(session, seed, 1);
                int before = root.CountFiles();
                before.ShouldBeGreaterThan(2);
                string prior = await ReadUndoAsync(session);
                var late = await SetUndoSavepointAsync(database, session, "late");
                await WriteUndoAsync(session, seed, 2);
                root.CountFiles().ShouldBeGreaterThan(before + 2);
                await late();
                // The savepoint was in memory; the files written since hold what was before it.
                root.CountFiles().ShouldBeInRange(before, before + 2);
                (await ReadUndoAsync(session)).ShouldBe(prior);
                await WriteUndoAsync(session, seed, 3);
                if (end == "savepoint")
                {
                    // The first chunk holds the savepoint and is part of the first file.
                    await early();
                    root.CountFiles().ShouldBe(1);
                    await WriteUndoAsync(session, seed, 4);
                }
                if (end == "rollback") { await transaction.RollbackAsync(); }
                else { await transaction.CommitAsync(); }
            }
            root.CountFiles().ShouldBe(0);
            actual = await ReadUndoAsync(session);
        }

        // Assert
        actual.ShouldBe(lasting);
        await using var reopened = await CreateSpillBuilder(root).BuildAsync();
        await using var reader = await (await reopened.OpenDatabaseAsync("undo")).CreateSessionAsync();
        (await ReadUndoAsync(reader)).ShouldBe(lasting);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Undo spill: a crash with spill files recovers the committed state and removes them")]
    public async Task UndoSpill_CrashWithFiles_ShouldRecoverAndSweep()
    {
        // Arrange
        using var root = new SpillRoot(undoFolder);
        await using var engine = await CreateSpillBuilder(root).BuildAsync();
        var database = await engine.CreateDatabaseAsync("undo");
        await using var session = await database.CreateSessionAsync();
        await PrepareUndoAsync(session);
        string committed = await ReadUndoAsync(session);
        await using var transaction = await session.BeginTransactionAsync();
        await WriteUndoAsync(session, 8, 1);
        // The abandoned work is in the files, as after an eviction, so recovery has to undo it.
        database.DataStorage.PageManager.FlushAll();

        // Act
        using var crashed = root.CopyAsCrash();
        crashed.CountFiles().ShouldBeGreaterThan(2);
        await using var recovered = await CreateSpillBuilder(crashed).BuildAsync();
        await using var reader = await (await recovered.OpenDatabaseAsync("undo")).CreateSessionAsync();

        // Assert
        crashed.CountFiles().ShouldBe(0);
        (await ReadUndoAsync(reader)).ShouldBe(committed);
        await using (var next = await reader.BeginTransactionAsync())
        {
            await WriteUndoAsync(reader, 9, 1);
            crashed.CountFiles().ShouldBeGreaterThan(2);
            await next.RollbackAsync();
        }
        (await ReadUndoAsync(reader)).ShouldBe(committed);
    }

    [UnixFact(DisplayName = "Cohesion Test [Database] - Undo spill: a rollback whose files are lost shows nobody the work, and the next open finishes it")]
    public async Task UndoSpill_FilesLost_ShouldHideTheWorkUntilTheNextOpen()
    {
        // Arrange
        using var root = new SpillRoot(undoFolder);
        var engine = await CreateSpillBuilder(root).BuildAsync();
        var database = await engine.CreateDatabaseAsync("undo");
        var session = await database.CreateSessionAsync();
        await PrepareUndoAsync(session);
        string committed = await ReadUndoAsync(session);
        var transaction = await session.BeginTransactionAsync();
        var savepoint = await SetUndoSavepointAsync(database, session, "early");
        await WriteUndoAsync(session, 12, 1);
        root.CountFiles().ShouldBeGreaterThan(2);

        // Act: the files can undo neither the work after the savepoint nor the whole transaction.
        root.LoseFiles();
        var failure = await Should.ThrowAsync<Exception>(savepoint);
        await transaction.RollbackAsync();

        // Assert: a statement reports the fenced transaction, and a model without savepoints the file.
        if (failure is DatabaseException coded) { coded.Diagnostics[0].Code.ShouldBe("CK04009"); }
        else { failure.ShouldBeOfType<StorageTempException>(); }
        transaction.State.ShouldBe(TransactionState.RolledBack);
        await using (var other = await database.CreateSessionAsync()) { (await ReadUndoAsync(other)).ShouldBe(committed); }
        // Closing tries the undo again and reports that it could not finish.
        await Should.ThrowAsync<AggregateException>(async () => await engine.DisposeAsync());
        await using var reopened = await CreateSpillBuilder(root).BuildAsync();
        await using var recovered = await (await reopened.OpenDatabaseAsync("undo")).CreateSessionAsync();
        root.CountFiles().ShouldBe(0);
        (await ReadUndoAsync(recovered)).ShouldBe(committed);
        await WriteUndoAsync(recovered, 13, 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Undo spill: readers and maintenance work on while a transaction writes files, reads them back and ends")]
    public async Task UndoSpill_ConcurrentReaders_ShouldSeeOnlyCommittedWork()
    {
        // Arrange
        using var root = new SpillRoot(undoFolder);
        var builder = CreateSpillBuilder(root);
        builder.Options.MaintenanceInterval = TimeSpan.FromMilliseconds(20);
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("undo");
        await using var session = await database.CreateSessionAsync();
        await PrepareUndoAsync(session);
        string committed = await ReadUndoAsync(session);
        var transaction = await session.BeginTransactionAsync();
        bool ended = false;

        // Act: undo reads files after each savepoint and at the end.
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(ReadUntilTheEndAsync)).ToArray();
        for (int part = 1; part <= 2; part++)
        {
            var savepoint = await SetUndoSavepointAsync(database, session, "part" + part);
            await WriteUndoAsync(session, 14, part);
            root.CountFiles().ShouldBeGreaterThan(2);
            await savepoint();
        }
        (await ReadUndoAsync(session)).ShouldBe(committed);
        await WriteUndoAsync(session, 14, 3);
        await transaction.RollbackAsync();
        await transaction.DisposeAsync();
        Volatile.Write(ref ended, true);

        // Assert: every read compares its answers.
        await Task.WhenAll(readers);
        root.CountFiles().ShouldBe(0);
        (await ReadUndoAsync(session)).ShouldBe(committed);

        async Task ReadUntilTheEndAsync()
        {
            await using var reader = await database.CreateSessionAsync();
            do { (await ReadUndoAsync(reader)).ShouldBe(committed); }
            while (!Volatile.Read(ref ended));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Undo spill: a refused spill fails one statement and leaves the database usable")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoSpill_WriteRefused_ShouldRollBackTheStatement(bool commit)
    {
        // Arrange
        using var root = new SpillRoot(undoFolder);
        await using var engine = await CreateSpillBuilder(root).BuildAsync();
        var database = await engine.CreateDatabaseAsync("undo");
        await using var session = await database.CreateSessionAsync();
        await PrepareUndoAsync(session);
        string committed = await ReadUndoAsync(session);
        string blocked = root.Block();
        var transaction = await session.BeginTransactionAsync();
        await WriteUndoAsync(session, 10, 0);
        string prefix = await ReadUndoAsync(session);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => WriteUndoAsync(session, 10, 1, oneStatement: true));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe(undoCode);
        failure.Message.ShouldContain("temporary storage");
        root.CountFiles().ShouldBe(0);
        if (UndoRefusalAborts)
        {
            // The model aborts an explicit transaction with any statement that failed.
            transaction.State.ShouldBe(TransactionState.Faulted);
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
            (await ReadUndoAsync(session)).ShouldBe(committed);
            transaction = await session.BeginTransactionAsync();
            await WriteUndoAsync(session, 10, 0);
        }
        (await ReadUndoAsync(session)).ShouldBe(prefix);
        File.Delete(blocked);
        await WriteUndoAsync(session, 10, 1, oneStatement: true);
        root.CountFiles().ShouldBeGreaterThan(2);
        string continued = await ReadUndoAsync(session);
        continued.ShouldNotBe(prefix);
        if (commit) { await transaction.CommitAsync(); }
        else { await transaction.RollbackAsync(); }
        await transaction.DisposeAsync();
        (await ReadUndoAsync(session)).ShouldBe(commit ? continued : committed);
        root.CountFiles().ShouldBe(0);
    }
}

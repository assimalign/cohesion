using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using static KeyValueTestHarness;

/// <summary>
/// A write outside an explicit transaction, or in a read-committed one, looks at its keys once it holds their
/// locks. It sees what the writer it waited for left behind, so it goes on and is never refused for it.
/// </summary>
[Collection(nameof(KeyValueDatabaseEventSourceCollection))]
public sealed class KeyValueSingleWriteTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Should decide by what the writer it waited for left behind")]
    [InlineData("replace", "put", true, "second")]
    [InlineData("replace", "delete", true, null)]
    [InlineData("replace", "ifAbsent", false, "first")]
    [InlineData("replace", "ifOld", false, "first")]
    [InlineData("insert", "put", true, "second")]
    [InlineData("insert", "delete", true, null)]
    [InlineData("insert", "ifAbsent", false, "first")]
    [InlineData("insert", "ifOld", false, "first")]
    [InlineData("delete", "put", true, "second")]
    [InlineData("delete", "delete", false, null)]
    [InlineData("delete", "ifAbsent", true, "second")]
    [InlineData("delete", "ifOld", false, null)]
    public async Task Write_KeyOfAnotherWriter_ShouldSeeItsCommitAsync(string change, string write, bool applies, string? expected)
    {
        foreach (bool explicitTransaction in new[] { false, true })
        {
            // Arrange: the first writer holds the key, and the second one waits for it.
            var token = TestTimeout.Token(30);
            var (engine, database) = await CreateAsync();
            await using var _ = engine;
            await using var first = await database.CreateSessionAsync(token);
            await using var second = await database.CreateSessionAsync(token);
            long old = change == "insert" ? 0 : (await database.PutAsync(first, Bytes("k"), Bytes("old"), cancellationToken: token)).ETag!.Value;
            await using var holder = await first.BeginTransactionAsync(token);
            long? left = null;
            if (change == "delete") { await database.TryDeleteAsync(first, Bytes("k"), cancellationToken: token); }
            else { left = (await database.PutAsync(first, Bytes("k"), Bytes("first"), cancellationToken: token)).ETag; }
            await using var transaction = explicitTransaction ? await second.BeginTransactionAsync(IsolationLevel.ReadCommitted, token) : null;

            // Act
            var pending = WriteAsync(second, write, old, token);
            bool waited = !pending.IsCompleted;
            await holder.CommitAsync(token);
            var (applied, etag) = await pending.WaitAsync(token);
            if (transaction is not null) { await transaction.CommitAsync(token); }

            // Assert: a condition that does not hold is an answer with the present etag, no error.
            waited.ShouldBeTrue();
            applied.ShouldBe(applies);
            if (!applies && write != "delete") { etag.ShouldBe(left); }
            var stored = await database.GetAsync(first, Bytes("k"), token);
            (stored is null ? null : Text(stored.Value.Value)).ShouldBe(expected);
            if (expected == "second") { stored!.Value.ETag.ShouldBe(etag!.Value); }
            await KeyValueStatisticsTests.AssertMatchesScanAsync(first, token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Should be refused in a snapshot transaction whose version somebody changed")]
    [InlineData("replace", "put", true)]
    [InlineData("replace", "delete", true)]
    [InlineData("replace", "ifAbsent", true)]
    [InlineData("replace", "ifOld", true)]
    [InlineData("delete", "put", true)]
    [InlineData("delete", "delete", true)]
    [InlineData("delete", "ifAbsent", true)]
    [InlineData("delete", "ifOld", true)]
    [InlineData("insert", "put", true)]
    [InlineData("insert", "delete", false)]
    [InlineData("insert", "ifAbsent", true)]
    [InlineData("insert", "ifOld", false)]
    public async Task Write_SnapshotTransaction_ShouldBeRefusedAsync(string change, string write, bool refused)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        long old = change == "insert" ? 0 : (await database.PutAsync(first, Bytes("k"), Bytes("old"), cancellationToken: token)).ETag!.Value;
        await using var transaction = await second.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        if (change == "delete") { await database.TryDeleteAsync(first, Bytes("k"), cancellationToken: token); }
        else { await database.PutAsync(first, Bytes("k"), Bytes("first"), cancellationToken: token); }

        // Act
        (bool Applied, long? ETag)? result = null;
        var failure = await Record.ExceptionAsync(async () => result = await WriteAsync(second, write, old, token));
        await transaction.CommitAsync(token);

        // Assert: a key that is absent for the transaction is a miss, everything else would answer by the old entry.
        if (refused) { failure.ShouldBeOfType<DatabaseTransactionAbortedException>().Message.ShouldContain("first-updater-wins", Case.Sensitive); }
        else { failure.ShouldBeNull(); result.ShouldBe((false, null)); }
        var stored = await database.GetAsync(first, Bytes("k"), token);
        (stored is null ? null : Text(stored.Value.Value)).ShouldBe(change == "delete" ? null : "first");
        await KeyValueStatisticsTests.AssertMatchesScanAsync(first, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Should work on the old entry when the writer it waited for rolls back")]
    [InlineData("put", "second")]
    [InlineData("delete", null)]
    [InlineData("ifAbsent", "old")]
    [InlineData("ifOld", "second")]
    public async Task Write_OtherWriterRollsBack_ShouldSeeTheOldEntryAsync(string write, string? expected)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        long old = (await database.PutAsync(first, Bytes("k"), Bytes("old"), cancellationToken: token)).ETag!.Value;
        await using var holder = await first.BeginTransactionAsync(token);
        await database.PutAsync(first, Bytes("k"), Bytes("first"), cancellationToken: token);

        // Act
        var pending = WriteAsync(second, write, old, token);
        bool waited = !pending.IsCompleted;
        await holder.RollbackAsync(token);
        var (applied, etag) = await pending.WaitAsync(token);

        // Assert
        waited.ShouldBeTrue();
        applied.ShouldBe(write != "ifAbsent");
        if (write == "ifAbsent") { etag.ShouldBe(old); }
        var stored = await database.GetAsync(first, Bytes("k"), token);
        (stored is null ? null : Text(stored.Value.Value)).ShouldBe(expected);
        await KeyValueStatisticsTests.AssertMatchesScanAsync(first, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Should not answer by a commit that is not confirmed")]
    [InlineData("put")]
    [InlineData("delete")]
    [InlineData("ifAbsent")]
    [InlineData("ifOld")]
    public async Task Write_CommitOfTheOtherWriterFails_ShouldBeRefusedAsync(string write)
    {
        // Arrange: several clients wait, so one of them gets its lock before the end of all waits reaches it.
        const int clients = 8;
        var token = TestTimeout.Token(30);
        var (engine, database) = await CreateAsync(options => Quiet(options, new FaultInjectingJournalStorageStrategy()));
        await using var _ = engine;
        await using var first = await database.CreateSessionAsync(token);
        long old = (await database.PutAsync(first, Bytes("k"), Bytes("old"), cancellationToken: token)).ETag!.Value;
        await using var holder = await first.BeginTransactionAsync(token);
        await database.TryDeleteAsync(first, Bytes("k"), cancellationToken: token);
        List<Task> pending = [];
        for (int client = 0; client < clients; client++) { pending.Add(WriteAsync(await database.CreateSessionAsync(token), write, old, token)); }
        bool waited = !pending.Exists(task => task.IsCompleted);

        // Act: the commit record may be lost, so nobody may say that the entry is gone.
        using (FaultInjectingJournalStorageStrategy.FailJournalWritesContaining(JournalRecordType.CommitTransaction))
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () => await holder.CommitAsync(token));
        }

        // Assert
        waited.ShouldBeTrue();
        foreach (var task in pending) { await Should.ThrowAsync<DatabaseOfflineException>(() => task.WaitAsync(token)); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single read: Should be refused when the database goes offline while it runs")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Get_DatabaseGoesOfflineWhileItRuns_ShouldBeRefusedAsync(bool explicitTransaction)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        var (engine, database) = await CreateAsync(options => Quiet(options, new FaultInjectingJournalStorageStrategy()));
        await using var _ = engine;
        await using var reading = await database.CreateSessionAsync(token);
        await database.PutAsync(reading, Bytes("k"), Bytes("old"), cancellationToken: token);
        await using var transaction = explicitTransaction ? await reading.BeginTransactionAsync(token) : null;
        database.DataStorage.EntryReading = () =>
        {
            database.DataStorage.EntryReading = null;
            database.DataStorage.TakeOffline(StorageOfflineCause.JournalSizeLimit, "test", new InvalidOperationException());
        };

        // Act
        var failure = await Should.ThrowAsync<DatabaseOfflineException>(async () => await database.GetAsync(reading, Bytes("k"), token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(KeyValueDatabase.OfflineCode);
        database.DataStorage.EntryReading.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Should replace what a younger transaction wrote while the command waited for another key")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Write_SecondKeyChangedByAYoungerTransaction_ShouldReplaceItAsync(bool explicitTransaction, bool crash)
    {
        // Arrange: the command waits for the key it locks first. A transaction that began after it changes the
        // other key and commits, so the version that the command replaces has the higher sequence.
        var token = TestTimeout.Token(30);
        var strategy = new FaultInjectingJournalStorageStrategy();
        var (engine, database) = await CreateAsync(options => Quiet(options, strategy));
        await using var _ = engine;
        await using var holding = await database.CreateSessionAsync(token);
        await using var writing = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await using var before = await database.CreateSessionAsync(token);
        await using var between = await database.CreateSessionAsync(token);
        string[] keys = [.. new[] { "a", "b" }.OrderBy(key => new IndexKey(Bytes(key)).Hash())];
        foreach (string key in keys) { await database.PutAsync(other, Bytes(key), Bytes("old"), cancellationToken: token); }
        await using var holder = await holding.BeginTransactionAsync(token);
        await database.PutAsync(holding, Bytes(keys[0]), Bytes("held"), cancellationToken: token);
        await using var transaction = explicitTransaction ? await writing.BeginTransactionAsync(IsolationLevel.ReadCommitted, token) : null;
        var pending = writing.ExecuteAsync(new KeyValueWriteRequest([.. keys.Select(key => new KeyValuePutRequest(Bytes(key), Bytes("new")))]), token).AsTask();
        bool waited = !pending.IsCompleted;
        await using var reading = await before.BeginTransactionAsync(token);
        (await ScanAsync(before, token)).ShouldBe("a=old b=old");
        long younger = (await database.PutAsync(other, Bytes(keys[1]), Bytes("younger"), cancellationToken: token)).ETag!.Value;
        await using var readingLater = await between.BeginTransactionAsync(token);
        string expectedBetween = await ScanAsync(between, token);

        // Act
        await holder.CommitAsync(token);
        long affected = (await pending.WaitAsync(token)).AffectedCount;
        if (transaction is not null) { await transaction.CommitAsync(token); }
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert: each snapshot keeps its own state, also after the purge.
        waited.ShouldBeTrue();
        affected.ShouldBe(2);
        (await ScanAsync(before, token)).ShouldBe("a=old b=old");
        expectedBetween.ShouldBe(keys[1] == "a" ? "a=younger b=old" : "a=old b=younger");
        (await ScanAsync(between, token)).ShouldBe(expectedBetween);
        (await ScanAsync(other, token)).ShouldBe("a=new b=new");
        (await database.GetAsync(other, Bytes(keys[1]), token))!.Value.ETag.ShouldBeLessThan(younger);
        if (crash)
        {
            // The versions of all three states are still there when the recovery reads them.
            using (FaultInjectingJournalStorageStrategy.FailJournalWritesContaining(JournalRecordType.CommitTransaction))
            {
                await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                    await database.PutAsync(other, Bytes("lost"), Bytes("v"), cancellationToken: token));
            }
            await engine.DisposeAsync();
            await using var reopened = KeyValueDatabaseEngine.Create("kv-tests", new() { StorageStrategy = strategy });
            var recovered = await reopened.OpenDatabaseAsync(DatabaseName, token);
            await using var observer = await recovered.CreateSessionAsync(token);
            (await ScanAsync(observer, token)).ShouldBe("a=new b=new");
            await KeyValueStatisticsTests.AssertMatchesScanAsync(observer, token);
            return;
        }
        await reading.CommitAsync(token);
        await readingLater.CommitAsync(token);
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await ScanAsync(other, token)).ShouldBe("a=new b=new");
        await KeyValueStatisticsTests.AssertMatchesScanAsync(other, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Many clients that write one key should all go through")]
    public async Task Put_ManyClientsOneKey_ShouldNeverBeRefusedAsync()
    {
        // Arrange
        const int clients = 8;
        const int writes = 150;
        var token = TestTimeout.Token(60);
        var (engine, database) = await CreateAsync();
        await using var _ = engine;

        // Act: plain puts, and deletes between them.
        var etags = await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(async () =>
        {
            List<long> own = [];
            await using var session = await database.CreateSessionAsync(token);
            for (int write = 0; write < writes; write++)
            {
                if (write % 10 == client) { await database.TryDeleteAsync(session, Bytes("k"), cancellationToken: token); }
                var result = await database.PutAsync(session, Bytes("k"), Bytes($"{client}:{write}"), cancellationToken: token);
                result.Applied.ShouldBeTrue();
                own.Add(result.ETag!.Value);
            }

            return own;
        }, token)));

        // Assert: the entry is the last put of one of the clients.
        etags.SelectMany(own => own).Distinct().Count().ShouldBe(clients * writes);
        await using var check = await database.CreateSessionAsync(token);
        var stored = (await database.GetAsync(check, Bytes("k"), token)).ShouldNotBeNull();
        int last = int.Parse(Text(stored.Value).Split(':')[0], CultureInfo.InvariantCulture);
        Text(stored.Value).ShouldBe($"{last}:{writes - 1}");
        stored.ETag.ShouldBe(etags[last][^1]);
        await KeyValueStatisticsTests.AssertMatchesScanAsync(check, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Single write: Clients that count with the expected etag should count exactly and see no error")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Put_ManyClientsCountWithTheETag_ShouldCountExactlyAsync(bool explicitTransaction)
    {
        // Arrange
        const int clients = 8;
        const int additions = 40;
        var token = TestTimeout.Token(60);
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var check = await database.CreateSessionAsync(token);

        // Act: a put whose condition does not hold brings the etag for the next read, and never throws.
        await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(async () =>
        {
            await using var session = await database.CreateSessionAsync(token);
            for (int addition = 0; addition < additions; addition++)
            {
                while (!await TryAddAsync(session)) { }
            }
        }, token)));

        // Assert
        Text((await database.GetAsync(check, Bytes("counter"), token))!.Value.Value).ShouldBe((clients * additions).ToString(CultureInfo.InvariantCulture));

        async Task<bool> TryAddAsync(KeyValueDatabaseSession session)
        {
            var transaction = explicitTransaction ? await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, token) : null;
            var current = await database.GetAsync(session, Bytes("counter"), token);
            int next = current is null ? 1 : int.Parse(Text(current.Value.Value), CultureInfo.InvariantCulture) + 1;
            var result = await database.PutAsync(session, Bytes("counter"), Bytes(next.ToString(CultureInfo.InvariantCulture)),
                current is null ? new() { OnlyIfAbsent = true } : new() { ExpectedETag = current.Value.ETag }, token);
            if (transaction is not null) { await transaction.CommitAsync(token); }
            return result.Applied;
        }
    }

    private static async Task<(bool Applied, long? ETag)> WriteAsync(KeyValueDatabaseSession session, string write, long old, CancellationToken token)
    {
        if (write == "delete") { return (await session.Database.TryDeleteAsync(session, Bytes("k"), cancellationToken: token), null); }
        KeyValuePutOptions options = write switch
        {
            "ifAbsent" => new() { OnlyIfAbsent = true },
            "ifOld" => new() { ExpectedETag = old },
            _ => new(),
        };
        var result = await session.Database.PutAsync(session, Bytes("k"), Bytes("second"), options, token);
        return (result.Applied, result.ETag);
    }

    private static void Quiet(KeyValueDatabaseEngineOptions options, FaultInjectingJournalStorageStrategy strategy)
    {
        options.StorageStrategy = strategy;
        options.CheckpointInterval = TimeSpan.FromHours(1);
        options.PageWriteBackInterval = TimeSpan.FromHours(1);
        options.MaintenanceInterval = TimeSpan.FromHours(1);
    }

    private static async Task<string> ScanAsync(KeyValueDatabaseSession session, CancellationToken token)
    {
        List<string> entries = [];
        await foreach (var entry in session.Database.ScanAsync(session, cancellationToken: token)) { entries.Add($"{Text(entry.Key)}={Text(entry.Value)}"); }
        return string.Join(' ', entries);
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using static KeyValueTestHarness;

/// <summary>
/// Several puts and deletes in one command: they apply together, or none of them does.
/// </summary>
[Collection(nameof(KeyValueDatabaseEventSourceCollection))]
public sealed class KeyValueWriteTests
{
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should apply puts and deletes together when every condition holds")]
    public async Task Write_AllConditionsHold_ShouldApplyTogether()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        long replaced = await PutAsync(session, "b", "1");
        long deleted = await PutAsync(session, "c", "1");
        await PutAsync(session, "d", "1");

        // Act
        var (rows, affected) = await WriteAsync(session, Put("e", "new"), Put("a", "new", new() { OnlyIfAbsent = true }),
            Put("b", "new", new() { ExpectedETag = replaced }), Delete("c", deleted), Delete("d"), Delete("missing"));

        // Assert: the rows are in the order of the writes, and all puts share the etag of the command.
        long etag = rows[0].ETag.ShouldNotBeNull();
        rows.ShouldBe([(true, etag), (true, etag), (true, etag), (true, null), (true, null), (true, null)]);
        etag.ShouldBeGreaterThan(deleted);
        affected.ShouldBe(5);
        (await ScanAsync(session)).ShouldBe("a=new b=new e=new");
        (await database.GetAsync(session, Bytes("b"), TestTimeout.Token()))!.Value.ETag.ShouldBe(etag);
        await KeyValueStatisticsTests.AssertMatchesScanAsync(session, TestTimeout.Token());
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should change nothing when one condition does not hold")]
    [InlineData("PUT a IF ABSENT")]
    [InlineData("PUT a IF 0")]
    [InlineData("PUT missing IF 0")]
    [InlineData("DELETE a IF 0")]
    [InlineData("DELETE missing IF 0")]
    public async Task Write_OneConditionMisses_ShouldChangeNothing(string missing)
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        long first = await PutAsync(session, "a", "1");
        long second = await PutAsync(session, "b", "1");
        string[] words = missing.Split(' ');
        KeyValueRequest missed = words switch
        {
            ["DELETE", var key, ..] => Delete(key, 0),
            [_, var key, _, "ABSENT"] => Put(key, "2", new() { OnlyIfAbsent = true }),
            [_, var key, ..] => Put(key, "2", new() { ExpectedETag = 0 }),
            _ => throw new ArgumentException(missing),
        };

        // Act
        var (rows, affected) = await WriteAsync(session, Put("b", "2", new() { ExpectedETag = second }), missed, Put("c", "2"), Delete("b2"));

        // Assert: each row has the current etag of its key.
        rows.ShouldBe([(false, second), (false, words[1] == "a" ? first : null), (false, null), (false, null)]);
        affected.ShouldBe(0);
        (await ScanAsync(session)).ShouldBe("a=1 b=1");
        await KeyValueStatisticsTests.AssertMatchesScanAsync(session, TestTimeout.Token());
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should leave nothing behind when the command fails after its changes")]
    public async Task Write_FailureAfterTheChanges_ShouldLeaveNothing()
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        await PutAsync(session, "a", "1");
        await PutAsync(session, "b", "1");
        KeyValueRequest[] writes = [Put("a", "2"), Delete("b"), Put("c", "2")];

        // Act
        KeyValueOperationExecutor.AfterWritesApplied = () => throw new InvalidOperationException();
        try { await Should.ThrowAsync<InvalidOperationException>(async () => await WriteAsync(session, writes)); }
        finally { KeyValueOperationExecutor.AfterWritesApplied = null; }

        // Assert
        (await ScanAsync(session)).ShouldBe("a=1 b=1");
        await KeyValueStatisticsTests.AssertMatchesScanAsync(session, TestTimeout.Token());
        (await WriteAsync(session, writes)).Affected.ShouldBe(3);
        (await ScanAsync(session)).ShouldBe("a=2 c=2");
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should be a part of the explicit transaction")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_ExplicitTransaction_ShouldEndWithIt(bool commit)
    {
        // Arrange
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await PutAsync(session, "a", "1");
        await using var transaction = await session.BeginTransactionAsync(TestTimeout.Token());

        // Act: the second command meets the versions that the first one wrote.
        var (rows, _) = await WriteAsync(session, Put("a", "2"), Put("b", "2"));
        await WriteAsync(session, Put("a", "3", new() { ExpectedETag = rows[0].ETag }), Delete("b", rows[1].ETag), Put("c", "3"));

        // Assert
        (await ScanAsync(session)).ShouldBe("a=3 c=3");
        (await ScanAsync(other)).ShouldBe("a=1");
        if (commit) { await transaction.CommitAsync(TestTimeout.Token()); }
        else { await transaction.RollbackAsync(TestTimeout.Token()); }
        (await ScanAsync(other)).ShouldBe(commit ? "a=3 c=3" : "a=1");
        await KeyValueStatisticsTests.AssertMatchesScanAsync(other, TestTimeout.Token());
    }

    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should fail as a whole when another transaction changed one of the keys")]
    [InlineData("b")]
    [InlineData("new")]
    public async Task Write_KeyChangedByAnotherTransaction_ShouldConflictAsAWhole(string changed)
    {
        // Arrange: the snapshot of the transaction does not have the change.
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await PutAsync(session, "a", "1");
        await PutAsync(session, "b", "1");
        await using var transaction = await session.BeginTransactionAsync(TestTimeout.Token());
        await PutAsync(other, changed, "other");

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
            await WriteAsync(session, Put("a", "2"), Put(changed, "2"), Put("c", "2")));

        // Assert: the transaction can go on, as after any other failed command.
        conflict.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV04101");
        (await ScanAsync(session)).ShouldBe("a=1 b=1");
        await PutAsync(session, "a", "3");
        await transaction.CommitAsync(TestTimeout.Token());
        (await ScanAsync(other)).ShouldBe(changed == "b" ? "a=3 b=other" : "a=3 b=1 new=other");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Commands over the same keys in any order should never deadlock or lose a change")]
    public async Task Write_ConcurrentTransfers_ShouldKeepTheSum()
    {
        // Arrange
        const int accounts = 5;
        const int transfers = 60;
        var (engine, database) = await CreateAsync();
        await using var _ = engine;
        await using var session = await database.CreateSessionAsync();
        await WriteAsync(session, [.. Enumerable.Range(0, accounts).Select(account => Put($"account:{account}", "100"))]);

        // Act: each transfer changes two accounts and writes an entry of its own.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            Random random = new(worker);
            await using var own = await database.CreateSessionAsync();
            for (int transfer = 0; transfer < transfers; transfer++)
            {
                int[] pair = [.. Enumerable.Range(0, accounts).OrderBy(_ => random.Next()).Take(2)];
                while (!await TryTransferAsync(own, pair[0], pair[1], $"transfer:{worker}:{transfer}"))
                {
                }
            }
        })));

        // Assert
        var entries = (await ScanAsync(session)).Split(' ').Select(entry => entry.Split('=')).ToArray();
        entries.Count(entry => entry[0].StartsWith("transfer:", StringComparison.Ordinal)).ShouldBe(4 * transfers);
        entries.Where(entry => entry[0].StartsWith("account:", StringComparison.Ordinal))
            .Sum(entry => int.Parse(entry[1], CultureInfo.InvariantCulture)).ShouldBe(accounts * 100);
        await KeyValueStatisticsTests.AssertMatchesScanAsync(session, TestTimeout.Token());
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should store a large command durably")]
    public async Task Write_ManyEntries_ShouldSurviveReopen()
    {
        // Arrange: only what the journal confirmed is there after the reopen.
        const int count = 5_000;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = KeyValueDatabaseEngine.Create("large-write", new()
        {
            StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true) { LoseUnconfirmedJournalOnReopen = true },
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("test", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        KeyValueRequest[] writes = [.. Enumerable.Range(0, count).Select(index => Put($"key:{index}", $"value {index}", new() { OnlyIfAbsent = true }))];

        // Act
        var result = await session.ExecuteAsync(new KeyValueWriteRequest(writes), timeout.Token);
        await session.DisposeAsync();
        await database.DisposeAsync();

        // Assert
        result.AffectedCount.ShouldBe(count);
        var reopened = await engine.OpenDatabaseAsync("test", timeout.Token);
        await using var reader = await reopened.CreateSessionAsync(timeout.Token);
        (await KeyValueStatisticsTests.ReadAsync(reader, timeout.Token)).Entries.ShouldBe(count);
        Text((await reopened.GetAsync(reader, Bytes("key:4999"), timeout.Token))!.Value.Value).ShouldBe("value 4999");
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Write: Should refuse no writes, another request and two writes for one key")]
    public void Create_InvalidWrites_ShouldThrow()
    {
        // Act / Assert
        Should.Throw<ArgumentNullException>(() => new KeyValueWriteRequest(null!));
        Should.Throw<ArgumentException>(() => new KeyValueWriteRequest([])).Message.ShouldContain("At least one put or delete is required.");
        Should.Throw<ArgumentException>(() => new KeyValueWriteRequest([new KeyValueGetRequest(Bytes("a"))])).Message.ShouldContain("not KeyValueGetRequest");
        Should.Throw<ArgumentException>(() => new KeyValueWriteRequest([null!])).Message.ShouldContain("not null");
        Should.Throw<ArgumentException>(() => new KeyValueWriteRequest([Put("a", "1"), Put("b", "1"), Delete("a")])).Message.ShouldContain("Two writes have the key '61'.");

        // The request keeps the writes that it was created with.
        List<KeyValueRequest> writes = [Put("a", "1")];
        var request = new KeyValueWriteRequest(writes);
        writes.Clear();
        request.Writes.ShouldHaveSingleItem();
        request.Operation.ShouldBe(KeyValueOperation.Write);
    }

    private static async Task<bool> TryTransferAsync(KeyValueDatabaseSession session, int from, int to, string name)
    {
        var source = (await session.Database.GetAsync(session, Bytes($"account:{from}"), TestTimeout.Token(30)))!.Value;
        var target = (await session.Database.GetAsync(session, Bytes($"account:{to}"), TestTimeout.Token(30)))!.Value;
        try
        {
            var (rows, _) = await WriteAsync(session, Put($"account:{from}", Add(source, -1), new() { ExpectedETag = source.ETag }),
                Put(name, "1", new() { OnlyIfAbsent = true }), Put($"account:{to}", Add(target, 1), new() { ExpectedETag = target.ETag }));
            return rows[0].Applied;
        }
        catch (DatabaseTransactionAbortedException conflict) when (conflict is not DatabaseTransactionDeadlockException)
        {
            return false;
        }

        static string Add(KeyValueEntry entry, int amount) => (int.Parse(Text(entry.Value), CultureInfo.InvariantCulture) + amount).ToString(CultureInfo.InvariantCulture);
    }

    private static KeyValuePutRequest Put(string key, string value, KeyValuePutOptions? options = null) => new(Bytes(key), Bytes(value), options);

    private static KeyValueDeleteRequest Delete(string key, long? expectedETag = null) => new(Bytes(key), expectedETag);

    private static async Task<long> PutAsync(KeyValueDatabaseSession session, string key, string value)
        => (await session.Database.PutAsync(session, Bytes(key), Bytes(value), cancellationToken: TestTimeout.Token())).ETag!.Value;

    private static async Task<(IReadOnlyList<(bool Applied, long? ETag)> Rows, long Affected)> WriteAsync(KeyValueDatabaseSession session, params KeyValueRequest[] writes)
    {
        await using var result = (await session.ExecuteAsync(new KeyValueWriteRequest(writes), TestTimeout.Token(30))).ShouldBeAssignableTo<DatabaseResultSet>()!;
        result.Columns.Select(column => (column.Name, column.Type)).ShouldBe([("applied", DatabaseType.Boolean), ("etag", DatabaseType.Int64)]);
        List<(bool, long?)> rows = [];
        await foreach (var row in result.GetRowsAsync(TestTimeout.Token()))
        {
            rows.Add((row.GetBoolean(0), (long?)row.GetValue(1)));
        }

        return (rows, result.AffectedCount);
    }

    private static async Task<string> ScanAsync(KeyValueDatabaseSession session)
    {
        List<string> entries = [];
        await foreach (var entry in session.Database.ScanAsync(session, cancellationToken: TestTimeout.Token()))
        {
            entries.Add($"{Text(entry.Key)}={Text(entry.Value)}");
        }

        return string.Join(' ', entries);
    }
}

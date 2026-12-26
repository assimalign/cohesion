using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

[Collection(nameof(KeyValueDatabaseEventSourceCollection))]
public sealed class KeyValueStatisticsTests
{
    private readonly ITestOutputHelper _output;

    public KeyValueStatisticsTests(ITestOutputHelper output) => _output = output;

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Statistics measure live payloads across conditional writes and version purge")]
    public async Task ExecuteAsync_VersionCleanup_ShouldKeepLiveTotals()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var (engine, database) = await KeyValueTestHarness.CreateAsync(options => options.MaintenanceInterval = TimeSpan.FromHours(1));
        await using var owner = engine;
        await using var session = await database.CreateSessionAsync(token);
        await using var other = await (await engine.CreateDatabaseAsync("other", token)).CreateSessionAsync(token);
        byte[] key = [0, 1, 0];
        byte[] value = [0, 0, 2, 3];
        var request = new KeyValueStatisticsRequest();
        request.Operation.ShouldBe(KeyValueOperation.KeySpaces);
        await using var empty = (await session.ExecuteAsync(request, token)).ShouldBeOfType<KeyValueMaterializedResultSet>();
        empty.Columns.Select(column => column.Name).ShouldBe(["entry_count", "approximate_bytes"]);
        empty.Columns.Select(column => column.Type).ShouldBe([DatabaseType.Int64, DatabaseType.Int64]);
        empty.AffectedCount.ShouldBe(-1);

        var first = await database.PutAsync(session, key, value, cancellationToken: token);
        (await ReadAsync(session, token)).ShouldBe((1L, 7L));
        (await database.PutAsync(session, key, ReadOnlyMemory<byte>.Empty, new() { OnlyIfAbsent = true }, token)).Applied.ShouldBeFalse();
        (await database.TryDeleteAsync(session, key, first.ETag + 1, token)).ShouldBeFalse();
        (await ReadAsync(session, token)).ShouldBe((1L, 7L));
        (await database.PutAsync(session, key, ReadOnlyMemory<byte>.Empty, new() { ExpectedETag = first.ETag }, token)).Applied.ShouldBeTrue();
        (await ReadAsync(session, token)).ShouldBe((1L, 3L));
        (await database.PutAsync(session, key, value, new() { ExpectedETag = first.ETag }, token)).Applied.ShouldBeFalse();
        (await database.TryDeleteAsync(session, value, cancellationToken: token)).ShouldBeFalse();
        await database.PutAsync(session, value, key, cancellationToken: token);
        (await database.TryDeleteAsync(session, value, cancellationToken: token)).ShouldBeTrue();

        (await ReadAsync(session, token)).ShouldBe((1L, 3L));
        database.Coordinator.RunVersionPurgePass(token).ShouldBeGreaterThan(0);
        (await ReadAsync(session, token)).ShouldBe((1L, 3L));
        await AssertMatchesScanAsync(session, token);
        (await ReadAsync(other, token)).ShouldBe((0L, 0L));
        await foreach (var row in empty.GetRowsAsync(token))
        {
            (row.GetInt64(0), row.GetInt64(1)).ShouldBe((0L, 0L));
        }
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Statistics reflect local writes, statement compensation and savepoint rollback")]
    public async Task ExecuteAsync_UndoAndCommit_ShouldPublishOnlyTheRetainedChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var (engine, database) = await KeyValueTestHarness.CreateAsync();
        await using var owner = engine;
        await using var session = await database.CreateSessionAsync(token);
        await using var observer = await database.CreateSessionAsync(token);
        byte[] key = [1];
        byte[] value = [2, 0, 3];
        await database.PutAsync(session, key, value, cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await database.PutAsync(session, value, value, cancellationToken: token);
        var point = await database.Coordinator.CreateSavepointAsync(transaction.Context, token);
        await database.TryDeleteAsync(session, key, cancellationToken: token);
        await database.PutAsync(session, value, key, cancellationToken: token);
        (await ReadAsync(session, token)).ShouldBe((1L, 4L));
        (await ReadAsync(observer, token)).ShouldBe((1L, 4L));

        await database.Coordinator.RollbackToSavepointAsync(transaction.Context, point, token);
        KeyValueOperationExecutor.AfterWritesApplied = () => throw new InvalidOperationException();
        try
        {
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await database.PutAsync(session, key, key, cancellationToken: token));
        }
        finally { KeyValueOperationExecutor.AfterWritesApplied = null; }

        (await ReadAsync(session, token)).ShouldBe((2L, 10L));
        (await ReadAsync(observer, token)).ShouldBe((1L, 4L));
        await transaction.CommitAsync(token);
        (await ReadAsync(observer, token)).ShouldBe((2L, 10L));
        await AssertMatchesScanAsync(observer, token);

        await using var aborted = await session.BeginTransactionAsync(token);
        await database.TryDeleteAsync(session, key, cancellationToken: token);
        (await ReadAsync(session, token)).ShouldBe((1L, 6L));
        (await ReadAsync(observer, token)).ShouldBe((2L, 10L));
        await aborted.RollbackAsync(token);
        (await ReadAsync(session, token)).ShouldBe((2L, 10L));
        await AssertMatchesScanAsync(session, token);
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair] - Statistics refresh the committed totals and include the caller's changes")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task ExecuteAsync_ConcurrentCommit_ShouldRefreshStatistics(IsolationLevel isolation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var (engine, database) = await KeyValueTestHarness.CreateAsync();
        await using var owner = engine;
        await using var session = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await using var transaction = await session.BeginTransactionAsync(isolation, token);
        byte[] own = [1];
        byte[] theirs = [2, 3];
        await database.PutAsync(session, own, own, cancellationToken: token);
        await using var writer = await other.BeginTransactionAsync(token);
        await database.PutAsync(other, theirs, theirs, cancellationToken: token);
        (await ReadAsync(session, token)).ShouldBe((1L, 2L));
        (await ReadAsync(other, token)).ShouldBe((1L, 4L));
        await writer.CommitAsync(token);
        (await ReadAsync(session, token)).ShouldBe((2L, 6L));
        (await database.GetAsync(session, theirs, token)).HasValue.ShouldBe(isolation == IsolationLevel.ReadCommitted);
        await transaction.RollbackAsync(token);
        (await ReadAsync(other, token)).ShouldBe((1L, 4L));
        await AssertMatchesScanAsync(other, token);
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Statistics follow randomized transactions and repeated reopen")]
    public async Task ExecuteAsync_RandomMutations_ShouldMatchEachFullEnumeration()
    {
        const int seed = 724593;
        _output.WriteLine($"Seed {seed}");
        var random = new Random(seed);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var engine = KeyValueDatabaseEngine.Create("statistics", new());
        var database = await engine.CreateDatabaseAsync("random", token);
        var keys = Enumerable.Range(0, 128).Select(BitConverter.GetBytes).ToArray();
        int operations = 0, reopens = 0;

        for (int group = 0; group < 640; group++)
        {
            await using (var session = await database.CreateSessionAsync(token))
            {
                int count = random.Next(1, 16);
                await using var transaction = count == 1 ? null : await session.BeginTransactionAsync(token);
                for (int change = 0; change < count; change++)
                {
                    var key = keys[random.Next(keys.Length)];
                    if (random.Next(5) < 3)
                    {
                        byte[] value = new byte[random.Next(97)];
                        random.NextBytes(value);
                        await database.PutAsync(session, key, value, cancellationToken: token);
                    }
                    else
                    {
                        await database.TryDeleteAsync(session, key, cancellationToken: token);
                    }
                    operations++;
                }

                string position = $"Seed {seed}, group {group}, operations {operations}";
                await AssertMatchesScanAsync(session, token, position);
                if (transaction is not null)
                {
                    if (random.Next(4) == 0) { await transaction.RollbackAsync(token); }
                    else { await transaction.CommitAsync(token); }
                    await AssertMatchesScanAsync(session, token, position);
                }
            }

            if (random.Next(17) == 0)
            {
                await database.DisposeAsync();
                database = await engine.OpenDatabaseAsync("random", token);
                await using var observer = await database.CreateSessionAsync(token);
                await AssertMatchesScanAsync(observer, token, $"Seed {seed}, reopen after group {group}");
                reopens++;
            }
        }

        _output.WriteLine($"Operations {operations}, reopens {reopens}");
        operations.ShouldBeGreaterThan(4_000);
        reopens.ShouldBeGreaterThan(10);
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Statistics exclude a writer waiting for commit durability")]
    public async Task ExecuteAsync_BeforeCommitFlush_ShouldExcludeWriter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = KeyValueDatabaseEngine.Create("durability", new()
        {
            StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true),
            Durability = StorageCommitDurability.Synchronous,
        });
        var database = await engine.CreateDatabaseAsync("test", token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var observer = await database.CreateSessionAsync(token);
        await using var transaction = await writer.BeginTransactionAsync(token);
        await database.PutAsync(writer, new byte[] { 1 }, new byte[] { 2 }, cancellationToken: token);
        using var pending = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var commit = DedicatedTestTask.Run(async () =>
        {
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
            {
                pending.Set();
                release.Wait(token);
            };
            try { await transaction.CommitAsync(token); }
            finally { FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }
        }, token);

        try
        {
            pending.Wait(token);
            (await ReadAsync(observer, token)).ShouldBe((0L, 0L));
        }
        finally { release.Set(); }

        await commit;
        (await ReadAsync(observer, token)).ShouldBe((1L, 2L));
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Eight independent writers keep statistics within committed inserts")]
    public async Task ExecuteAsync_ParallelWriters_ShouldStayWithinCommittedBounds()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var (engine, database) = await KeyValueTestHarness.CreateAsync();
        await using var owner = engine;
        await using var observer = await database.CreateSessionAsync(token);
        using var written = new CountdownEvent(8);
        using var start = new ManualResetEventSlim();
        var writers = Enumerable.Range(0, 8).Select(id => DedicatedTestTask.Run(async () =>
        {
            await using var session = await database.CreateSessionAsync(token);
            for (int group = 0; group < 32; group++)
            {
                await using var transaction = await session.BeginTransactionAsync(token);
                for (int item = 0; item < 4; item++)
                {
                    byte[] key = [(byte)id, (byte)group, (byte)item];
                    await database.PutAsync(session, key, key, cancellationToken: token);
                }

                if (group == 0)
                {
                    written.Signal();
                    start.Wait(token);
                }

                await transaction.CommitAsync(token);
            }
        }, token)).ToArray();
        Task all = Task.WhenAll(writers);

        try
        {
            written.Wait(token);
            (await ReadAsync(observer, token)).ShouldBe((0L, 0L));
        }
        finally { start.Set(); }

        long previous = 0;
        do
        {
            var totals = await ReadAsync(observer, token);
            // The next independent scan is an upper bound even for commits that
            // became visible before the committing method returned to its caller.
            var committed = await EnumerateAsync(observer, token);
            totals.Entries.ShouldBeInRange(previous, committed.Entries);
            (totals.Entries % 4).ShouldBe(0);
            totals.Bytes.ShouldBe(totals.Entries * 6);
            previous = totals.Entries;
        }
        while (!all.IsCompleted);

        await all;
        (await ReadAsync(observer, token)).ShouldBe((1_024L, 6_144L));
        await AssertMatchesScanAsync(observer, token);
    }

    internal static async Task AssertMatchesScanAsync(KeyValueDatabaseSession session, CancellationToken token, string? because = null)
    {
        var actual = await ReadAsync(session, token);
        actual.ShouldBe(await EnumerateAsync(session, token), because);
    }

    internal static async Task<(long Entries, long Bytes)> ReadAsync(KeyValueDatabaseSession session, CancellationToken token)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(new KeyValueStatisticsRequest(), token);
        await using var rows = result.GetRowsAsync(token).GetAsyncEnumerator(token);
        (await rows.MoveNextAsync()).ShouldBeTrue();
        var totals = (rows.Current.GetInt64(0), rows.Current.GetInt64(1));
        (await rows.MoveNextAsync()).ShouldBeFalse();
        return totals;
    }

    private static async Task<(long Entries, long Bytes)> EnumerateAsync(KeyValueDatabaseSession session, CancellationToken token)
    {
        long count = 0, bytes = 0;
        await foreach (var entry in session.Database.ScanAsync(session, cancellationToken: token))
        {
            count++;
            bytes += entry.Key.Length + entry.Value.Length;
        }
        return (count, bytes);
    }
}

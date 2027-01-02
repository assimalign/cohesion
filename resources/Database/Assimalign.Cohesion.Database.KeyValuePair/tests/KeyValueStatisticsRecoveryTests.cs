using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

public sealed class KeyValueStatisticsRecoveryTests
{
    private readonly ITestOutputHelper _output;

    public KeyValueStatisticsRecoveryTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [KeyValuePair] - Open refuses a missing or invalid statistics record on a registered tree")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenDatabaseAsync_DamagedTotals_ShouldRefuseWithoutRecounting(bool missing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = KeyValueDatabaseEngine.Create("integrity", new());
        var database = await engine.CreateDatabaseAsync("test", token);
        await using (var writer = await database.CreateSessionAsync(token))
        {
            await database.PutAsync(writer, new byte[] { 1 }, new byte[] { 2 }, cancellationToken: token);
        }

        var page = (PageId)1L;
        var storage = database.DataStorage;
        byte[] record = storage.ReadEntry(page, 0).ToArray();
        record.Length.ShouldBe(32);
        BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(16)).ShouldBe(1);
        BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(24)).ShouldBe(2);
        using (var bracket = storage.BeginTransaction())
        {
            if (missing) { storage.DeleteEntry(bracket, page, 0); }
            else
            {
                BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16), -1);
                storage.UpdateEntry(bracket, page, 0, record);
            }
            bracket.Commit();
        }
        await database.DisposeAsync();

        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(
            async () => await engine.OpenDatabaseAsync("test", token));
        failure.PageId.ShouldBe(page);
        engine.TryGetDatabase("test", out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [KeyValuePair] - Every complete and torn journal frame recovers consistent statistics")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_EveryJournalBoundary_ShouldMatchRecoveredEntries(bool commit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = KeyValueDatabaseEngine.Create("recovery", new()
        {
            StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("source", token);
        await using var writer = await database.CreateSessionAsync(token);
        byte[] first = [1];
        byte[] second = [2];
        byte[] third = [3];
        byte[] fourth = [4];
        byte[] value = [0, 1, 2, 0];
        await database.PutAsync(writer, first, value, cancellationToken: token);
        await database.PutAsync(writer, second, value, cancellationToken: token);
        database.Coordinator.Checkpoint(token);
        database.DataStorage.WriteAheadJournal.Flush();
        int start = JournalFrames.PhysicalEnd(strategy.Capture("source").Journal);

        await using var transaction = await writer.BeginTransactionAsync(token);
        await database.PutAsync(writer, first, second, cancellationToken: token);
        await database.TryDeleteAsync(writer, second, cancellationToken: token);
        await database.PutAsync(writer, third, value, cancellationToken: token);
        await database.PutAsync(writer, third, first, cancellationToken: token);
        await database.PutAsync(writer, fourth, value, cancellationToken: token);
        if (commit) { await transaction.CommitAsync(token); }
        else { await transaction.RollbackAsync(token); }
        database.DataStorage.WriteAheadJournal.Flush();

        // WAL frames carry an Int32 body length, piece number, body and checksum. Preserve
        // the checkpoint data and cut the live journal before cleanup can repair it.
        byte[] snapshot = strategy.Capture("source").Journal;
        byte[] journal = snapshot[..JournalFrames.PhysicalEnd(snapshot)];
        int frames = 0;
        for (int end = start; end < journal.Length;)
        {
            int body = BinaryPrimitives.ReadInt32LittleEndian(journal.AsSpan(end));
            body.ShouldBePositive();
            end = checked(end + 3 * sizeof(int) + body);
            end.ShouldBeLessThanOrEqualTo(journal.Length);
            await VerifyAsync(end - 1, committed: false);
            await VerifyAsync(end, committed: commit && end == journal.Length);
            frames++;
        }
        frames.ShouldBeGreaterThan(10);
        _output.WriteLine($"Journal frames {frames}, recovery images {2 * frames}");

        async Task VerifyAsync(int length, bool committed)
        {
            string image = "image" + length;
            strategy.CopyDatabase("source", image, length);
            var recovered = await engine.OpenDatabaseAsync(image, token);
            await using (var reader = await recovered.CreateSessionAsync(token))
            {
                string boundary = $"Journal length {length} of {journal.Length}";
                await KeyValueStatisticsTests.AssertMatchesScanAsync(reader, token, boundary);
                (await KeyValueStatisticsTests.ReadAsync(reader, token)).ShouldBe(committed ? (3L, 9L) : (2L, 10L), boundary);
            }
            await recovered.DisposeAsync();
        }
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair] - Recovery reverses only the uncommitted changes across a checkpoint and interrupted scrub")]
    public async Task OpenDatabaseAsync_CheckpointWithOpenWriter_ShouldRestoreOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("checkpoint", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var source = await engine.CreateDatabaseAsync("source", token);
        await using var writer = await source.CreateSessionAsync(token);
        await using var concurrent = await source.CreateSessionAsync(token);
        byte[] key = [0];
        byte[] value = [3, 0];
        await source.PutAsync(writer, key, value, cancellationToken: token);
        await using var transaction = await writer.BeginTransactionAsync(token);
        await source.TryDeleteAsync(writer, key, cancellationToken: token);
        for (int index = 1; index <= 160; index++)
        {
            await source.PutAsync(writer, new byte[] { (byte)index }, value, cancellationToken: token);
        }

        source.Coordinator.Checkpoint(token);
        await source.PutAsync(concurrent, value, key, cancellationToken: token);
        await source.PutAsync(writer, key, key, cancellationToken: token);
        await source.PutAsync(writer, key, value, cancellationToken: token);
        source.DataStorage.WriteBackDirtyPages(int.MaxValue);
        source.DataStorage.WriteAheadJournal.Flush();
        strategy.CopyDatabase("source", "restart");

        int images = 0;
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
            strategy.CopyDatabase("restart", "scrub" + images++);
        KeyValueDatabase recovered;
        try { recovered = await engine.OpenDatabaseAsync("restart", token); }
        finally { FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }

        images.ShouldBeGreaterThan(1);
        await VerifyAsync(recovered);
        for (int index = 0; index < images; index++)
        {
            await VerifyAsync(await engine.OpenDatabaseAsync("scrub" + index, token));
        }

        async Task VerifyAsync(KeyValueDatabase database)
        {
            await using (var reader = await database.CreateSessionAsync(token))
            {
                await KeyValueStatisticsTests.AssertMatchesScanAsync(reader, token);
                (await KeyValueStatisticsTests.ReadAsync(reader, token)).ShouldBe((2L, 6L));
            }
            await database.DisposeAsync();
        }
    }
}

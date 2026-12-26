using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests;

public sealed class BlobContainerStatisticsTests
{
    [Fact(DisplayName = "Cohesion Test [Blob] - Container statistics: Each snapshot counts the versions that it sees")]
    public async Task GetContainerStatisticsAsync_RetainedHistory_ShouldFollowEachSnapshot()
    {
        CancellationToken token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("statistics", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("app", token);
        await using var writer = await database.CreateSessionAsync(token);
        var container = await writer.CreateContainerAsync("files", token);
        var id = await database.RunAsync(writer, operation =>
            ValueTask.FromResult(database.Catalog.FindContainer("files", operation.Context.Snapshot)!.Value.Id), token);
        var latest = DateTimeOffset.UnixEpoch.AddMinutes(1);
        await SaveEmptyBlobAsync(writer, id, "a", latest, token);
        await SaveEmptyBlobAsync(writer, id, "z", DateTimeOffset.UnixEpoch, token);
        await using var reader = await database.CreateSessionAsync(token);
        await using var held = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        for (int version = 1; version <= 32; version++)
        {
            await SaveEmptyBlobAsync(writer, id, "z", DateTimeOffset.UnixEpoch.AddSeconds(version), token);
        }

        var current = await writer.GetContainerStatisticsAsync("files", token);
        (current.BlobCount, current.TotalBytes, current.LastModified).ShouldBe((2L, 0L, (DateTimeOffset?)latest));
        (await container.DeleteAsync("a", token)).ShouldBeTrue();

        var pinned = await reader.GetContainerStatisticsAsync("files", token);
        (pinned.BlobCount, pinned.TotalBytes, pinned.LastModified).ShouldBe((2L, 0L, (DateTimeOffset?)latest));
        await held.CommitAsync(token);
        var refreshed = await reader.GetContainerStatisticsAsync("files", token);
        (refreshed.BlobCount, refreshed.TotalBytes, refreshed.LastModified)
            .ShouldBe((1L, 0L, (DateTimeOffset?)DateTimeOffset.UnixEpoch.AddSeconds(32)));
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container statistics: The catalog answers from memory and reads no page")]
    public async Task GetContainerStatisticsAsync_PagesOutOfMemory_ShouldReadNoPage()
    {
        // Arrange: the blobs fill many metadata pages, and the pool keeps one of them.
        const int blobCount = 64;
        CancellationToken token = TestTimeout.Token(30);
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = BlobDatabaseEngine.Create("statistics", new()
        {
            StorageStrategy = strategy,
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("app", token);
        await using var session = await database.CreateSessionAsync(token);
        var container = await session.CreateContainerAsync("files", token);
        string suffix = new('x', 1200);
        for (int index = 0; index < blobCount; index++)
        {
            await using var blob = await container.OpenWriteAsync($"{index:D2}-{suffix}", cancellationToken: token);
        }
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        database.DataStorage.BufferPoolCapacity = 1;
        int reads = 0;
        strategy.BeforeDataRead = () => reads++;

        // Act
        long counted = (await session.GetContainerStatisticsAsync("files", token)).BlobCount;

        // Assert
        counted.ShouldBe(blobCount);
        reads.ShouldBe(0);
        strategy.BeforeDataRead = null;
        await transaction.RollbackAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Blob] - Container statistics: Cancellation interrupts the catalog scan")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(600)]
    public async Task GetContainerStatistics_Canceled_ShouldStopTheScan(int blobCount)
    {
        // Arrange
        CancellationToken token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("statistics", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("app", token);
        await using var session = await database.CreateSessionAsync(token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        Guid id = Guid.NewGuid();
        for (int index = 0; index < blobCount; index++)
        {
            await SaveEmptyBlobAsync(session, id, $"{index:D4}", DateTimeOffset.UnixEpoch, token);
        }
        var snapshot = transaction.Context.Snapshot;
        database.Catalog.GetContainerStatistics(id, snapshot, token).BlobCount.ShouldBe(blobCount);

        // Act
        Action count = () => database.Catalog.GetContainerStatistics(id, snapshot, new CancellationToken(canceled: true));

        // Assert
        Should.Throw<OperationCanceledException>(count);
        await transaction.RollbackAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container statistics: Missing containers use the ordinary container diagnostic")]
    public async Task GetContainerStatisticsAsync_MissingContainer_ShouldReportContainerDiagnostic()
    {
        CancellationToken token = TestTimeout.Token();
        await using var engine = BlobDatabaseEngine.Create("statistics", new());
        var database = await engine.CreateDatabaseAsync("app", token);
        await using var session = await database.CreateSessionAsync(token);

        var error = await Should.ThrowAsync<DatabaseException>(() => session.GetContainerStatisticsAsync("missing", token).AsTask());

        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB01001");
    }

    private static ValueTask<bool> SaveEmptyBlobAsync(BlobDatabaseSession session, Guid id, string name, DateTimeOffset time, CancellationToken token)
        => session.Database.RunAsync(session, async operation =>
        {
            await session.Database.LockDatabaseAsync(operation.Context, token);
            await session.Database.Catalog.SaveBlobAsync(new BlobCatalogEntry(id, name, 0, null, 1, time, time, 0, 0), operation.Context, token);
            return true;
        }, token);
}

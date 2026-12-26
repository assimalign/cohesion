using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Blob.Tests;

/// <summary>
/// A write that conflicts with a transaction that committed after its snapshot is refused with
/// CB04002, and the message names what that transaction changed: the blob, the container or its blobs.
/// Only a transaction that keeps its snapshot is refused (<see cref="BlobSingleWriteTests"/>).
/// </summary>
public sealed class BlobWriteConflictTests
{
    private const string blobConflict = "Write-write conflict on blob 'one' of container 'items': another transaction wrote or deleted it after this transaction's snapshot (first-updater-wins). Retry the transaction.";
    private const string containerChanged = "Container 'items' changed after this transaction's snapshot: another transaction created, dropped or changed it. Retry the transaction.";
    private const string blobsChanged = "The blobs of container 'items' changed after this transaction's snapshot: another transaction wrote or deleted at least one. Retry the transaction.";

    [Theory(DisplayName = "Cohesion Test [Blob] - Write conflict: Should name the blob another transaction changed")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WriteAsync_ChangedAfterSnapshot_ShouldNameTheBlobAsync(bool delete, bool otherDeletes)
    {
        // Arrange
        await using var engine = BlobDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var otherItems = await other.CreateContainerAsync("items", CancellationToken.None);
        await WriteAsync(otherItems, "one");
        var items = await session.GetContainerAsync("items", CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        if (otherDeletes) { await otherItems.DeleteAsync("one", CancellationToken.None); }
        else { await WriteAsync(otherItems, "one"); }

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
        {
            if (delete) { await items.DeleteAsync("one", CancellationToken.None); }
            else { await WriteAsync(items, "one"); }
        });

        // Assert
        ShouldBeConflict(failure, blobConflict);
    }

    [Theory(DisplayName = "Cohesion Test [Blob] - Write conflict: Should say what changed in a container that is dropped")]
    [InlineData(false, blobsChanged)]
    [InlineData(true, containerChanged)]
    public async Task DropContainerAsync_ChangedAfterSnapshot_ShouldNameWhatChangedAsync(bool replaced, string expected)
    {
        // Arrange
        await using var engine = BlobDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var otherItems = await other.CreateContainerAsync("items", CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        if (replaced)
        {
            await other.DropContainerAsync("items", CancellationToken.None);
            await other.CreateContainerAsync("items", CancellationToken.None);
        }
        else { await WriteAsync(otherItems, "one"); }

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await session.DropContainerAsync("items", CancellationToken.None));

        // Assert
        ShouldBeConflict(failure, expected);
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Write conflict: Should name the container another transaction created first")]
    public async Task CreateContainerAsync_CreatedAfterSnapshot_ShouldNameTheContainerAsync()
    {
        // Arrange
        await using var engine = BlobDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await other.CreateContainerAsync("items", CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await session.CreateContainerAsync("items", CancellationToken.None));

        // Assert
        ShouldBeConflict(failure, containerChanged);
    }

    private static async Task WriteAsync(BlobContainer container, string name)
    {
        await using var stream = await container.OpenWriteAsync(name, cancellationToken: CancellationToken.None);
        await stream.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
    }

    private static void ShouldBeConflict(DatabaseTransactionAbortedException failure, string expected)
    {
        failure.Message.ShouldBe(expected);
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CB04002");
        diagnostic.Message.ShouldBe(expected);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
    }
}

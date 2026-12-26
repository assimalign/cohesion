using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests;

/// <summary>
/// A transaction can end on another thread while one of its operations still runs: a caller's
/// rollback, or the session closing. An operation still waiting for another writer then
/// fails and never keeps a grant, and an operation between its physical brackets applies none
/// after the end, so nothing the rolled-back transaction did outlives it. The Documents engine pins
/// the same rules in <c>DocumentLifecycleTests</c>.
/// </summary>
public sealed class BlobLifecycleTests
{
    /// <summary>
    /// An operation waiting for another writer when its transaction ends never keeps the lock, so the next writer is not blocked.
    /// </summary>
    /// <param name="disposeSession">True to end the waiter by closing its session; false to roll its transaction back.</param>
    /// <param name="isolation">The waiter's isolation level.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Lifecycle: an ended waiter never keeps the lock")]
    [InlineData(true, IsolationLevel.Snapshot)]
    [InlineData(false, IsolationLevel.Snapshot)]
    [InlineData(true, IsolationLevel.ReadCommitted)]
    [InlineData(false, IsolationLevel.ReadCommitted)]
    public async Task DeleteAsync_TransactionEndsWhileWaitingForAnotherWriter_ShouldReleaseLateGrant(bool disposeSession, IsolationLevel isolation)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var engine = BlobDatabaseEngine.Create("blob-engine", new());
        var database = await engine.CreateDatabaseAsync("lifecycle", timeout.Token);
        var container = await AutocommitContainer.CreateAsync(database, "files", timeout.Token);
        await using var first = await database.CreateSessionAsync(timeout.Token);
        await using var waiting = await database.CreateSessionAsync(timeout.Token);
        var firstFiles = await first.GetContainerAsync("files", timeout.Token);
        var waitingFiles = await waiting.GetContainerAsync("files", timeout.Token);
        await using var firstTransaction = await first.BeginTransactionAsync(timeout.Token);
        await WriteAsync(firstFiles, "first", timeout.Token);
        await using var waitingTransaction = await waiting.BeginTransactionAsync(isolation, timeout.Token);

        // The delete runs synchronously until the existing writer forces its first asynchronous
        // wait, so no timing delay is needed to establish the race.
        var pending = waitingFiles.DeleteAsync("first", timeout.Token).AsTask();
        bool parked = !pending.IsCompleted;

        // Act
        if (disposeSession)
        {
            await waiting.DisposeAsync();
        }
        else
        {
            await waitingTransaction.RollbackAsync(timeout.Token);
        }
        var stateAfterEnd = waitingTransaction.State;
        await firstTransaction.CommitAsync(timeout.Token);
        var error = await Should.ThrowAsync<DatabaseException>(async () => await pending.WaitAsync(timeout.Token));
        await WriteAsync(container, "after", timeout.Token);
        await WriteAsync(container, "first", timeout.Token);

        // Assert
        parked.ShouldBeTrue();
        stateAfterEnd.ShouldBe(TransactionState.RolledBack);
        error.ShouldBeAssignableTo<DatabaseTransactionAbortedException>();
        (await container.GetPropertiesAsync("after", timeout.Token)).ShouldNotBeNull();
        (await container.GetPropertiesAsync("first", timeout.Token)).ShouldNotBeNull();
    }

    /// <summary>
    /// A request that reaches the queue after the end of its transaction has emptied it is granted like any
    /// other. The operation finds the end and gives the lock back, or nobody would.
    /// </summary>
    /// <param name="change">What the ended transaction asks for.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Lifecycle: a lock granted after the end of its transaction goes back")]
    [InlineData("blob")]
    [InlineData("container")]
    [InlineData("database")]
    public async Task LockAsync_TransactionHasEnded_ShouldGiveTheLockBack(string change)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var engine = BlobDatabaseEngine.Create("blob-engine", new());
        var database = await engine.CreateDatabaseAsync("lifecycle", timeout.Token);
        var ended = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);
        await database.Coordinator.RollbackAsync(ended, timeout.Token);
        var next = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => LockAsync(ended));
        var granted = LockAsync(next);
        bool waited = !granted.IsCompleted;
        await granted.WaitAsync(timeout.Token);
        await database.Coordinator.RollbackAsync(next, timeout.Token);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK04002");
        waited.ShouldBeFalse();

        Task LockAsync(TransactionContext context) => (change switch
        {
            "blob" => database.LockBlobAsync(context, "files", "one", timeout.Token),
            "container" => database.LockContainerAsync(context, "files", timeout.Token),
            _ => database.LockDatabaseAsync(context, timeout.Token),
        }).AsTask();
    }

    /// <summary>
    /// A rollback on another thread can come at any place of a change. What the change does after it is refused
    /// with the abort, and also when the purge has taken the content that it was going to delete.
    /// </summary>
    /// <param name="change">What the ended transaction does.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Lifecycle: a change after the end of its transaction is refused with the abort")]
    [InlineData("saveContainer")]
    [InlineData("deleteContainer")]
    [InlineData("saveBlob")]
    [InlineData("deleteBlob")]
    [InlineData("deleteContent")]
    public async Task Change_TransactionHasEnded_ShouldReportTheAbort(string change)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var engine = BlobDatabaseEngine.Create("blob-engine", new());
        var database = await engine.CreateDatabaseAsync("lifecycle", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        var files = await session.CreateContainerAsync("files", timeout.Token);
        await WriteAsync(files, "one", timeout.Token);
        var ended = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);
        var container = database.Catalog.FindContainer("files", ended.Snapshot)!.Value;
        var blob = database.Catalog.FindBlob(container.Id, "one", ended.Snapshot)!.Value;
        await database.Coordinator.RollbackAsync(ended, timeout.Token);
        if (change == "deleteContent")
        {
            await files.DeleteAsync("one", timeout.Token);
            database.Coordinator.RunVersionPurgePass(timeout.Token);
        }

        // Act
        var failure = await Should.ThrowAsync<TransactionAbortedException>(async () =>
        {
            switch (change)
            {
                case "saveContainer": await database.Catalog.SaveContainerAsync(container, ended, timeout.Token); break;
                case "deleteContainer": await database.Catalog.DeleteContainerAsync(container.Id, ended, timeout.Token); break;
                case "saveBlob": await database.Catalog.SaveBlobAsync(blob, ended, timeout.Token); break;
                case "deleteBlob": await database.Catalog.DeleteBlobAsync(container.Id, "one", ended, timeout.Token); break;
                default: await database.DataStorage.TombstoneContentAsync(database.Coordinator, ended, BlobDatabase.Content(blob), timeout.Token); break;
            }
        });

        // Assert
        database.TranslateFailure(failure).ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB04001");
        (failure.InnerException is not null).ShouldBe(change == "deleteContent");
        (await files.GetPropertiesAsync("one", timeout.Token) is null).ShouldBe(change == "deleteContent");
    }

    /// <summary>
    /// A rollback or a session close while a large delete of the transaction is under way leaves the
    /// blob whole through a checkpoint, a reopen and a version-purge pass: the delete applies no
    /// physical bracket once its transaction's end has begun (#1225 review). Before, the delete went
    /// on tombstoning content chunks with the rolled-back sequence; once the checkpoint truncated the
    /// abort record, recovery read those tombstones as committed and the purge reclaimed the content
    /// of a blob that was never deleted.
    /// </summary>
    /// <param name="disposeSession">True to end the transaction by closing its session; false to roll it back.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Lifecycle: ending a transaction under a running delete keeps the blob through restart and purge")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAsync_TransactionEndsWhileDeleteRuns_ShouldKeepBlobThroughRestartAndPurge(bool disposeSession)
    {
        // Arrange: a file-backed database holding a multi-chunk blob, with quiet background workers.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string directory = Path.Combine(Path.GetTempPath(), "cohesion-Blob-lifecycle", Guid.NewGuid().ToString("N"));
        var options = new BlobDatabaseEngineOptions
        {
            RootPath = FileSystemPath.Parse(directory),
            MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1),
        };
        byte[] content = new byte[1024 * 1024];
        new Random(1225).NextBytes(content);
        try
        {
            bool deleteParked;
            Exception deleteError;
            await using (var engine = BlobDatabaseEngine.Create("blob-engine", options))
            {
                var database = await engine.CreateDatabaseAsync("db", timeout.Token);
                var container = await AutocommitContainer.CreateAsync(database, "files", timeout.Token);
                await using (var upload = await container.OpenWriteAsync("big", cancellationToken: timeout.Token))
                {
                    await upload.WriteAsync(content, timeout.Token);
                }
                var session = await database.CreateSessionAsync(timeout.Token);
                var files = await session.GetContainerAsync("files", timeout.Token);
                var transaction = await session.BeginTransactionAsync(timeout.Token);

                // Another transaction's statement holds the apply gate, so the delete takes its
                // locks and then stops before its first chunk bracket.
                var gateHolder = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);
                using var gateHeld = new ManualResetEventSlim();
                using var releaseGate = new ManualResetEventSlim();
                var holding = Task.Factory.StartNew(() => database.Coordinator.ApplyStatementAsync(gateHolder, _ =>
                {
                    gateHeld.Set();
                    releaseGate.Wait(timeout.Token);
                    return 0;
                }).AsTask().GetAwaiter().GetResult(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                gateHeld.Wait(timeout.Token);
                var deleting = files.DeleteAsync("big", timeout.Token).AsTask();
                deleteParked = !deleting.IsCompleted;

                // Act
                if (disposeSession)
                {
                    await session.DisposeAsync();
                }
                else
                {
                    await transaction.RollbackAsync(timeout.Token);
                }
                releaseGate.Set();
                await holding.WaitAsync(timeout.Token);
                deleteError = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await deleting.WaitAsync(timeout.Token));
                await database.Coordinator.RollbackAsync(gateHolder, timeout.Token);
                await session.DisposeAsync();
                database.Coordinator.Checkpoint();
            }

            await using var reopened = BlobDatabaseEngine.Create("blob-engine", options);
            var loaded = await reopened.OpenDatabaseAsync("db", timeout.Token);
            loaded.Coordinator.RunVersionPurgePass(timeout.Token);
            var loadedFiles = await AutocommitContainer.GetAsync(loaded, "files", timeout.Token);
            var properties = await loadedFiles.GetPropertiesAsync("big", timeout.Token);
            byte[] stored = await ReadAsync(loadedFiles, "big", timeout.Token);

            // Assert
            deleteParked.ShouldBeTrue();
            deleteError.ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB04001");
            deleteError.InnerException.ShouldBeOfType<TransactionAbortedException>();
            properties.ShouldNotBeNull().Length.ShouldBe(content.Length);
            stored.AsSpan().SequenceEqual(content).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>
    /// The end of a transaction waits until a change that the storage already holds is in the catalog in
    /// memory too. An undo that ran between the two would find nothing to take back there, and the
    /// directory would keep a change that every later snapshot reads as committed.
    /// </summary>
    /// <param name="change">The change that the transaction makes.</param>
    /// <param name="disposeSession">True to end the transaction by closing its session; false to roll it back.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Lifecycle: an end between the storage and the catalog in memory takes back both")]
    [InlineData("create", true)]
    [InlineData("create", false)]
    [InlineData("drop", true)]
    [InlineData("drop", false)]
    [InlineData("write", true)]
    [InlineData("write", false)]
    [InlineData("replace", true)]
    [InlineData("replace", false)]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    public async Task CatalogChange_TransactionEndsBeforeTheDirectoryChanges_ShouldLeaveNothing(string change, bool disposeSession)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = BlobDatabaseEngine.Create("blob-engine", new());
        var database = await engine.CreateDatabaseAsync("lifecycle", timeout.Token);
        var container = await AutocommitContainer.CreateAsync(database, "files", timeout.Token);
        await AutocommitContainer.CreateAsync(database, "empty", timeout.Token);
        await WriteAsync(container, "kept", timeout.Token);
        var before = await container.GetPropertiesAsync("kept", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        var files = await session.GetContainerAsync("files", timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(timeout.Token);
        Task? ending = null;
        bool ended = true;
        database.Catalog.DirectoryChanging = () =>
        {
            database.Catalog.DirectoryChanging = null;
            using (ExecutionContext.SuppressFlow())
            {
                ending = Task.Run(async () =>
                {
                    if (disposeSession) { await session.DisposeAsync(); } else { await transaction.RollbackAsync(timeout.Token); }
                });
            }
            // An end that does not wait for this change is over long before that.
            ended = ending.Wait(TimeSpan.FromMilliseconds(250));
        };

        // Act: the change itself may succeed or report the end.
        await Record.ExceptionAsync(async () => await (change switch
        {
            "create" => session.CreateContainerAsync("created", timeout.Token).AsTask(),
            "drop" => session.DropContainerAsync("empty", timeout.Token).AsTask(),
            "delete" => files.DeleteAsync("kept", timeout.Token).AsTask(),
            _ => WriteAsync(files, change == "write" ? "written" : "kept", timeout.Token),
        }));
        await ending.ShouldNotBeNull().WaitAsync(timeout.Token);

        // Assert
        ended.ShouldBeFalse();
        await using var observer = await database.CreateSessionAsync(timeout.Token);
        (await observer.GetContainersAsync(timeout.Token).ToArrayAsync(timeout.Token)).Select(found => found.Name).ShouldBe(["empty", "files"]);
        (await container.GetPropertiesAsync("written", timeout.Token)).ShouldBeNull();
        (await container.GetPropertiesAsync("kept", timeout.Token)).ShouldBe(before);
        (await ReadAsync(container, "kept", timeout.Token)).ShouldBe("kept"u8.ToArray());

        // The names are free for the next writer.
        await AutocommitContainer.CreateAsync(database, "created", timeout.Token);
        await WriteAsync(container, "written", timeout.Token);
        await container.DeleteAsync("kept", timeout.Token);
        (await container.GetPropertiesAsync("kept", timeout.Token)).ShouldBeNull();
    }

    private static async Task WriteAsync(BlobContainer container, string name, CancellationToken cancellationToken)
    {
        await using var stream = await container.OpenWriteAsync(name, cancellationToken: cancellationToken);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(name), cancellationToken);
    }

    private static async Task WriteAsync(AutocommitContainer container, string name, CancellationToken cancellationToken)
    {
        await using var stream = await container.OpenWriteAsync(name, cancellationToken: cancellationToken);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(name), cancellationToken);
    }

    private static async Task<byte[]> ReadAsync(BlobContainer container, string name, CancellationToken cancellationToken)
    {
        await using var stream = await container.OpenReadAsync(name, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    private static async Task<byte[]> ReadAsync(AutocommitContainer container, string name, CancellationToken cancellationToken)
    {
        await using var stream = await container.OpenReadAsync(name, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}

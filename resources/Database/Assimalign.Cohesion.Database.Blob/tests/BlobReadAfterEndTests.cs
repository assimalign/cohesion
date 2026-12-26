using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests;

/// <summary>
/// A download keeps its content only as long as its transaction runs. When the transaction ends on another
/// thread during a read, the version purge can take the content at that moment, and a rollback takes back the
/// content that the transaction wrote itself. Another blob can then get the place. The read reports the end,
/// as a read that starts after the end does.
/// </summary>
public sealed class BlobReadAfterEndTests
{
    private const int chunks = 4;

    /// <summary>
    /// The transaction of a download ends in the middle of a read, and the content is gone or replaced before the read goes on.
    /// </summary>
    /// <param name="end">
    /// How the transaction ends: "rollback"; "undo", a rollback that has taken back the blob, which the transaction wrote, and has
    /// not finished; "dispose", the same with the disposal of the database; "close", an explicit transaction and its session;
    /// "autocommit", the session of a single download; or "stream", only the stream itself.
    /// </param>
    /// <param name="isolation">The isolation level of the transaction.</param>
    /// <param name="replaced">True when the content of another blob has taken the place of the content.</param>
    /// <param name="chunk">The chunk that the read is about to take when the transaction ends.</param>
    /// <param name="readAsync">True to read asynchronously.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Download: a read whose transaction ends meanwhile reports the end")]
    [InlineData("rollback", IsolationLevel.Snapshot, false, 0, true)]
    [InlineData("rollback", IsolationLevel.Snapshot, false, 2, false)]
    [InlineData("rollback", IsolationLevel.Snapshot, true, 0, false)]
    [InlineData("rollback", IsolationLevel.Snapshot, true, 3, true)]
    [InlineData("undo", IsolationLevel.Snapshot, false, 1, false)]
    [InlineData("undo", IsolationLevel.ReadCommitted, false, 0, true)]
    [InlineData("dispose", IsolationLevel.Snapshot, false, 2, true)]
    [InlineData("dispose", IsolationLevel.ReadCommitted, false, 0, false)]
    [InlineData("close", IsolationLevel.Snapshot, false, 1, true)]
    [InlineData("close", IsolationLevel.Snapshot, true, 1, false)]
    [InlineData("close", IsolationLevel.ReadCommitted, false, 1, false)]
    [InlineData("close", IsolationLevel.ReadCommitted, true, 1, true)]
    [InlineData("autocommit", IsolationLevel.Snapshot, false, 0, false)]
    [InlineData("autocommit", IsolationLevel.Snapshot, true, 0, true)]
    [InlineData("stream", IsolationLevel.ReadCommitted, false, 1, true)]
    [InlineData("stream", IsolationLevel.ReadCommitted, true, 1, false)]
    public async Task Read_TransactionEndsMeanwhile_ShouldReportTheEndAsync(string end, IsolationLevel isolation, bool replaced, int chunk, bool readAsync)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = BlobDatabaseEngine.Create("blob-engine", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("downloads", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        var files = await writer.CreateContainerAsync("files", timeout.Token);
        bool holdsUndo = end is "undo" or "dispose";
        if (!holdsUndo) { await WriteAsync(files, "read", 1, timeout.Token); }
        // Only a transaction that is older can take the content from a transaction that goes on.
        var older = end == "stream" ? await writer.BeginTransactionAsync(isolation, timeout.Token) : null;
        var session = await database.CreateSessionAsync(timeout.Token);
        var transaction = end == "autocommit" ? null : await session.BeginTransactionAsync(isolation, timeout.Token);
        var container = await session.GetContainerAsync("files", timeout.Token);
        using var undo = new UndoHold();
        var ending = Task.CompletedTask;
        if (holdsUndo)
        {
            database.Coordinator.ApplyMemoryChange(transaction!.Context, undo, () => 0);
            await WriteAsync(container, "read", 1, timeout.Token);
        }
        var stream = await container.OpenReadAsync("read", timeout.Token);
        var lookup = holdsUndo ? null : await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);
        var snapshot = (lookup ?? transaction!.Context).Snapshot;
        var content = BlobDatabase.Content(database.Catalog.FindBlob(database.Catalog.FindContainer("files", snapshot)!.Value.Id, "read", snapshot)!.Value);
        if (lookup is not null) { await database.Coordinator.RollbackAsync(lookup, timeout.Token); }
        int reads = 0;
        Exception? wrong = null;
        database.DataStorage.ContentReading = () =>
        {
            // The read hides an error of this callback behind the end, so the test keeps it.
            if (reads++ == chunk) { wrong = Record.ExceptionAsync(EndAsync).GetAwaiter().GetResult(); }
        };
        var buffer = new byte[(chunk + 1) * BlobChunkCodec.PayloadSize];

        // Act
        var failure = await Record.ExceptionAsync(async () => _ = readAsync
            ? await stream.ReadAsync(buffer, timeout.Token) : stream.Read(buffer, 0, buffer.Length));

        // Assert
        wrong.ShouldBeNull();
        reads.ShouldBe(chunk + 1);
        buffer.ShouldAllBe(value => value == 0);
        string? expected = end switch { "rollback" or "undo" => "CK04002", "close" or "autocommit" => "CK07004", _ => null };
        foreach (var error in new[] { failure, await Record.ExceptionAsync(async () => _ = await stream.ReadAsync(buffer, timeout.Token)) })
        {
            if (expected is null) { error.ShouldBeOfType<ObjectDisposedException>(); }
            else { error.ShouldBeOfType<DatabaseException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(expected); }
        }
        undo.Release();
        await ending;
        await Record.ExceptionAsync(async () => await stream.DisposeAsync());
        if (end is "rollback" or "undo") { (await session.GetContainerAsync("files", timeout.Token)).Name.ShouldBe("files"); }
        await session.DisposeAsync();

        async Task EndAsync()
        {
            database.DataStorage.ContentReading = null;
            if (holdsUndo)
            {
                ending = Task.Run(async () => await (end == "undo" ? transaction!.RollbackAsync(timeout.Token) : database.DisposeAsync()));
                await undo.Reached.WaitAsync(timeout.Token);
                transaction!.Context.State.ShouldBe(TransactionState.Active);
            }
            else
            {
                await (end switch
                {
                    "rollback" => transaction!.RollbackAsync(timeout.Token),
                    "stream" => stream.DisposeAsync(),
                    _ => session.DisposeAsync(),
                });
                await files.DeleteAsync("read", timeout.Token);
                if (older is not null)
                {
                    await older.CommitAsync(timeout.Token);
                    await session.GetContainerAsync("files", timeout.Token);
                }
                database.Coordinator.RunVersionPurgePass(timeout.Token);
            }
            if (replaced) { await WriteAsync(files, "other", 2, timeout.Token); }

            // The place of the content is what the case says.
            await using var place = database.DataStorage.OpenRead(content);
            var found = new byte[content.Length];
            var gone = await Record.ExceptionAsync(async () => await place.ReadAsync(found, timeout.Token));
            if (!replaced) { gone.ShouldNotBeNull(); }
            found.Take(BlobChunkCodec.PayloadSize).ShouldAllBe(value => value == (replaced ? 2 : 0));
        }
    }

    /// <summary>
    /// A listing whose transaction is being rolled back does not find what the rollback has already taken back.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Blob] - Listing: a rollback that is still running ends the operation")]
    public async Task Run_RollbackIsTakingBackTheBlobs_ShouldReportTheEndAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = BlobDatabaseEngine.Create("blob-engine", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("listings", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.CreateContainerAsync("files", timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        using var undo = new UndoHold();
        database.Coordinator.ApplyMemoryChange(transaction.Context, undo, () => 0);
        await WriteAsync(await session.GetContainerAsync("files", timeout.Token), "own", 1, timeout.Token);
        var rollback = Task.CompletedTask;
        int found = -1;
        Exception? refused = null;

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await database.RunAsync(session, async operation =>
        {
            rollback = Task.Run(async () => await transaction.RollbackAsync(timeout.Token));
            await undo.Reached.WaitAsync(timeout.Token);
            var container = database.Catalog.FindContainer("files", operation.Context.Snapshot)!.Value;
            found = database.Catalog.GetBlobs(container.Id, null, operation.Context.Snapshot).Count;
            refused = Record.Exception(operation.EnsureActive);
            undo.Release();
            return found;
        }, timeout.Token));

        // Assert
        found.ShouldBe(0);
        refused.ShouldBeOfType<DatabaseException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK04002");
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK04002");
        await rollback;
    }

    private static async Task WriteAsync(BlobContainer container, string name, byte value, CancellationToken cancellationToken)
    {
        await using var stream = await container.OpenWriteAsync(name, cancellationToken: cancellationToken);
        await stream.WriteAsync(Enumerable.Repeat(value, chunks * BlobChunkCodec.PayloadSize).ToArray(), cancellationToken);
    }

    // The first change of the transaction, which a rollback takes back last. It holds the rollback there.
    private sealed class UndoHold : RecordVersionIndex, IDisposable
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        internal Task Reached => _reached.Task;

        internal void Release() => _released.Set();

        protected override void OnStatementRolledBackCore()
        {
            _reached.TrySetResult();
            _released.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        public void Dispose() => Release();
    }
}

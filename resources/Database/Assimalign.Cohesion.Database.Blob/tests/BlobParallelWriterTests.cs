using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Database.Blob.Tests;

/// <summary>
/// A writer keeps other writers only from the blob that it changes, so writers of different blobs run side
/// by side for as long as their uploads take. A container that is created or dropped, and the declared
/// containers of a database, wait for the writers below them. What waits holds nothing that others need,
/// and ends with its transaction or with the token of its caller.
/// </summary>
public sealed class BlobParallelWriterTests
{
    private const int large = 100_000;

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: a change beside an open upload does not wait for it")]
    [InlineData("upload")]
    [InlineData("replace")]
    [InlineData("delete")]
    [InlineData("sameNameInAnotherContainer")]
    [InlineData("createContainer")]
    [InlineData("dropContainer")]
    public async Task Write_BesideAnOpenUpload_ShouldNotWaitForItAsync(string change)
    {
        // Arrange: the upload has stored chunks, and its transaction is open.
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        var items = await first.CreateContainerAsync("items", token);
        await first.CreateContainerAsync("others", token);
        await WriteAsync(items, "old", 1, 10, token);
        var beside = await second.GetContainerAsync("items", token);
        var upload = await items.OpenWriteAsync("slow", cancellationToken: token);
        await upload.WriteAsync(Content(2, large), token);

        // Act
        await (change switch
        {
            "upload" => WriteAsync(beside, "quick", 3, large, token),
            "replace" => WriteAsync(beside, "old", 3, large, token),
            "delete" => beside.DeleteAsync("old", token).AsTask(),
            "sameNameInAnotherContainer" => WriteAsync(await second.GetContainerAsync("others", token), "slow", 3, large, token),
            "createContainer" => second.CreateContainerAsync("created", token).AsTask(),
            _ => second.DropContainerAsync("others", token).AsTask(),
        });
        var during = await NamesAsync(beside, token);
        await upload.WriteAsync(Content(4, large), token);
        await upload.DisposeAsync();

        // Assert: the change was visible while the upload was open, and the upload is whole.
        during.ShouldBe(change switch { "upload" => ["old", "quick"], "delete" => [], _ => ["old"] });
        (await ReadAsync(beside, "slow", token)).ShouldBe([.. Content(2, large), .. Content(4, large)]);
        if (change is "upload" or "replace")
        {
            (await ReadAsync(beside, change == "upload" ? "quick" : "old", token)).ShouldBe(Content(3, large));
        }
        if (change == "sameNameInAnotherContainer")
        {
            (await ReadAsync(await second.GetContainerAsync("others", token), "slow", token)).ShouldBe(Content(3, large));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: a second writer of one name waits for the first and sees how it ended")]
    [InlineData("upload", true, "CB04002")]
    [InlineData("upload", false, null)]
    [InlineData("delete", true, "CB04002")]
    [InlineData("delete", false, null)]
    [InlineData("dropContainer", true, "CB04002")]
    [InlineData("dropContainer", false, null)]
    [InlineData("declare", true, null)]
    [InlineData("declare", false, null)]
    public async Task Write_OfWhatAnotherWriterChanges_ShouldWaitForItsEndAsync(string change, bool commits, string? expectedCode)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        var items = await first.CreateContainerAsync("items", token);
        await WriteAsync(items, "one", 1, 10, token);
        var waitingItems = await second.GetContainerAsync("items", token);
        await using var transaction = await first.BeginTransactionAsync(token);
        await WriteAsync(items, "one", 2, large, token);

        // Act
        var pending = change switch
        {
            "upload" => WriteAsync(waitingItems, "one", 3, large, token),
            "delete" => waitingItems.DeleteAsync("one", token).AsTask(),
            "dropContainer" => second.DropContainerAsync("items", token).AsTask(),
            _ => database.ProvisionContainersAsync(new HashSet<string> { "items", "declared" }, token).AsTask(),
        };
        bool waited = !pending.IsCompleted;
        if (commits) { await transaction.CommitAsync(token); }
        else { await transaction.RollbackAsync(token); }
        var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));

        // Assert
        waited.ShouldBeTrue();
        if (expectedCode is null) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(expectedCode); }
        await using var observer = await database.CreateSessionAsync(token);
        if (change == "dropContainer" && !commits)
        {
            (await Should.ThrowAsync<DatabaseException>(() => observer.GetContainerAsync("items", token).AsTask()))
                .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB01001");
            return;
        }
        var stored = await observer.GetContainerAsync("items", token);
        if (change == "delete" && !commits) { (await NamesAsync(stored, token)).ShouldBeEmpty(); }
        else { (await ReadAsync(stored, "one", token)).ShouldBe(commits ? Content(2, large) : change == "upload" ? Content(3, large) : Content(1, 10)); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: an upload waits for the drop of its container and is refused after it")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenWriteAsync_ContainerBeingDropped_ShouldWaitForTheDropAsync(bool commits)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await first.CreateContainerAsync("items", token);
        var items = await second.GetContainerAsync("items", token);
        await using var transaction = await first.BeginTransactionAsync(token);
        await first.DropContainerAsync("items", token);

        // Act
        var pending = WriteAsync(items, "one", 1, large, token);
        bool waited = !pending.IsCompleted;
        if (commits) { await transaction.CommitAsync(token); }
        else { await transaction.RollbackAsync(token); }
        var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));

        // Assert
        waited.ShouldBeTrue();
        if (commits) { failure.ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB04002"); }
        else
        {
            failure.ShouldBeNull();
            (await ReadAsync(items, "one", token)).ShouldBe(Content(1, large));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: a transaction drops a container although a writer waits for a blob that it has changed")]
    [InlineData("upload", true)]
    [InlineData("upload", false)]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    public async Task DropContainerAsync_WriterWaitsForABlobOfTheTransaction_ShouldNotBeADeadlockAsync(string change, bool commits)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        var items = await first.CreateContainerAsync("items", token);
        await WriteAsync(items, "one", 1, 10, token);
        var waitingItems = await second.GetContainerAsync("items", token);
        await using var transaction = await first.BeginTransactionAsync(token);
        await WriteAsync(items, "one", 2, large, token);
        var pending = change == "upload" ? WriteAsync(waitingItems, "one", 3, large, token) : waitingItems.DeleteAsync("one", token).AsTask();

        // Act: the waiting writer holds nothing that the drop needs.
        await first.DropContainerAsync("items", token);
        bool waited = !pending.IsCompleted;
        if (commits) { await transaction.CommitAsync(token); }
        else { await transaction.RollbackAsync(token); }
        var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));

        // Assert
        waited.ShouldBeTrue();
        if (commits)
        {
            failure.ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB04002");
            (await ListContainersAsync(first, token)).ShouldBeEmpty();
            return;
        }
        failure.ShouldBeNull();
        if (change == "delete") { (await NamesAsync(items, token)).ShouldBeEmpty(); }
        else { (await ReadAsync(items, "one", token)).ShouldBe(Content(3, large)); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: an upload that had to wait keeps its container like any other")]
    [InlineData("dropContainer")]
    [InlineData("declare")]
    public async Task OpenWriteAsync_AfterItHasWaited_ShouldKeepItsContainerAsync(string change)
    {
        // Arrange: the second upload waited for the blob with no lock at all, and has it now.
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await using var third = await database.CreateSessionAsync(token);
        var items = await first.CreateContainerAsync("items", token);
        var waitingItems = await second.GetContainerAsync("items", token);
        await using var transaction = await first.BeginTransactionAsync(token);
        await WriteAsync(items, "one", 1, 10, token);
        var opening = waitingItems.OpenWriteAsync("one", cancellationToken: token).AsTask();
        bool uploadWaited = !opening.IsCompleted;
        await transaction.RollbackAsync(token);
        var upload = await opening.WaitAsync(token);
        await upload.WriteAsync(Content(2, large), token);

        // Act
        var pending = change == "dropContainer"
            ? third.DropContainerAsync("items", token).AsTask()
            : database.ProvisionContainersAsync(new HashSet<string> { "items", "declared" }, token).AsTask();
        bool waited = !pending.IsCompleted;
        await upload.DisposeAsync();
        var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));

        // Assert
        uploadWaited.ShouldBeTrue();
        waited.ShouldBeTrue();
        if (change == "declare") { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB04002"); }
        (await ReadAsync(items, "one", token)).ShouldBe(Content(2, large));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: a wait ends with the token of its caller, and the upload before it goes on")]
    [InlineData("upload")]
    [InlineData("dropContainer")]
    [InlineData("declare")]
    public async Task Write_CanceledWhileItWaits_ShouldLeaveTheUploadAndLaterWritersAloneAsync(string change)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        var items = await first.CreateContainerAsync("items", token);
        var waitingItems = await second.GetContainerAsync("items", token);
        var upload = await items.OpenWriteAsync("slow", cancellationToken: token);
        await upload.WriteAsync(Content(1, large), token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = change switch
        {
            "upload" => WriteAsync(waitingItems, "slow", 2, 10, cancellation.Token),
            "dropContainer" => second.DropContainerAsync("items", cancellation.Token).AsTask(),
            _ => database.ProvisionContainersAsync(new HashSet<string> { "declared" }, cancellation.Token).AsTask(),
        };
        bool waited = !pending.IsCompleted;

        // Act: a writer of another blob queues behind the canceled request, or passes it.
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => pending.WaitAsync(token));
        await WriteAsync(waitingItems, "after", 3, large, token);
        await upload.DisposeAsync();
        await second.DropContainerAsync("items", token);

        // Assert: nothing of the canceled request is left behind that a drop would wait for.
        waited.ShouldBeTrue();
        await using var observer = await database.CreateSessionAsync(token);
        (await ListContainersAsync(observer, token)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: two transactions that wait for each other end with a deadlock for one of them")]
    public async Task OpenWriteAsync_TwoTransactionsInOppositeOrder_ShouldRefuseOneAsADeadlockAsync()
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        var firstItems = await first.CreateContainerAsync("items", token);
        var secondItems = await second.GetContainerAsync("items", token);
        await using var firstTransaction = await first.BeginTransactionAsync(token);
        await using var secondTransaction = await second.BeginTransactionAsync(token);
        await WriteAsync(firstItems, "a", 1, large, token);
        await WriteAsync(secondItems, "b", 2, large, token);
        var pending = WriteAsync(firstItems, "b", 3, large, token);
        bool waited = !pending.IsCompleted;

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionDeadlockException>(() => WriteAsync(secondItems, "a", 4, large, token));
        await pending.WaitAsync(token);
        await firstTransaction.CommitAsync(token);
        await secondTransaction.RollbackAsync(token);

        // Assert: the refused transaction is rolled back whole, and the other one commits both blobs.
        waited.ShouldBeTrue();
        failure.Diagnostics.ShouldNotBeEmpty();
        (await ReadAsync(firstItems, "a", token)).ShouldBe(Content(1, large));
        (await ReadAsync(firstItems, "b", token)).ShouldBe(Content(3, large));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: the rollback of one upload takes nothing of the upload beside it back")]
    public async Task RollbackAsync_BesideAnotherUpload_ShouldKeepTheOtherUploadAsync()
    {
        // Arrange: the chunks and the catalog records of both uploads share pages.
        var token = TestTimeout.Token(30);
        var strategy = new FaultInjectingJournalStorageStrategy();
        byte[] kept;
        await using (var engine = BlobDatabaseEngine.Create("parallel-writers", Quiet(strategy)))
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var first = await database.CreateSessionAsync(token);
            await using var second = await database.CreateSessionAsync(token);
            var firstItems = await first.CreateContainerAsync("items", token);
            var secondItems = await second.GetContainerAsync("items", token);
            await using var firstTransaction = await first.BeginTransactionAsync(token);
            await using var secondTransaction = await second.BeginTransactionAsync(token);
            await using (var firstUpload = await firstItems.OpenWriteAsync("rolled", cancellationToken: token))
            await using (var secondUpload = await secondItems.OpenWriteAsync("kept", cancellationToken: token))
            {
                for (int i = 0; i < 20; i++)
                {
                    await firstUpload.WriteAsync(Content(i, 5_000), token);
                    await secondUpload.WriteAsync(Content(100 + i, 5_000), token);
                }
            }
            kept = [.. Enumerable.Range(100, 20).SelectMany(seed => Content(seed, 5_000))];

            // Act
            await firstTransaction.RollbackAsync(token);
            var beforeTheCommit = await ReadAsync(secondItems, "kept", token);
            await secondTransaction.CommitAsync(token);
            database.Coordinator.RunVersionPurgePass(token);

            // Assert
            beforeTheCommit.ShouldBe(kept);
            (await NamesAsync(firstItems, token)).ShouldBe(["kept"]);
            (await ReadAsync(firstItems, "kept", token)).ShouldBe(kept);
        }
        await using var reopened = BlobDatabaseEngine.Create("parallel-writers", Quiet(strategy));
        await using var observer = await (await reopened.OpenDatabaseAsync("db", token)).CreateSessionAsync(token);
        var loaded = await observer.GetContainerAsync("items", token);
        (await NamesAsync(loaded, token)).ShouldBe(["kept"]);
        (await ReadAsync(loaded, "kept", token)).ShouldBe(kept);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: a crash during two uploads leaves neither, or the one that has committed")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpenDatabaseAsync_CrashDuringTwoUploads_ShouldKeepOnlyWhatHasCommittedAsync(bool committed, bool pagesWritten)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = BlobDatabaseEngine.Create("parallel-writers", Quiet(strategy));
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        var firstItems = await first.CreateContainerAsync("items", token);
        var secondItems = await second.GetContainerAsync("items", token);
        await WriteAsync(firstItems, "old", 1, large, token);
        var replacing = await firstItems.OpenWriteAsync("old", cancellationToken: token);
        var adding = await secondItems.OpenWriteAsync("new", cancellationToken: token);
        for (int i = 0; i < 20; i++)
        {
            await replacing.WriteAsync(Content(2, 5_000), token);
            await adding.WriteAsync(Content(3, 5_000), token);
        }

        // Act: the copies hold what the files hold at this moment.
        if (committed) { await replacing.DisposeAsync(); }
        database.DataStorage.WriteAheadJournal.Flush(forceDurable: false);
        if (pagesWritten) { database.DataStorage.WriteBackDirtyPages(int.MaxValue); }
        strategy.CopyDatabase("db", "image");
        if (!committed) { await replacing.DisposeAsync(); }
        await adding.DisposeAsync();
        var image = await engine.OpenDatabaseAsync("image", token);

        // Assert
        await using var observer = await image.CreateSessionAsync(token);
        var items = await observer.GetContainerAsync("items", token);
        (await NamesAsync(items, token)).ShouldBe(["old"]);
        (await ReadAsync(items, "old", token)).ShouldBe(committed ? [.. Enumerable.Range(0, 20).SelectMany(_ => Content(2, 5_000))] : Content(1, large));
        await WriteAsync(items, "after", 4, large, token);
        (await ReadAsync(items, "after", token)).ShouldBe(Content(4, large));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Parallel writers: many clients at once leave what their successful writes say")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Write_ManyClientsAtOnce_ShouldLeaveWhatTheirSuccessfulWritesSayAsync(int seed)
    {
        // Arrange: each client writes its own names and also some that all clients write.
        const int clients = 6, steps = 60;
        var token = TestTimeout.Token(60);
        var strategy = new FaultInjectingJournalStorageStrategy();
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await using (var engine = BlobDatabaseEngine.Create("parallel-writers", Quiet(strategy)))
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using (var session = await database.CreateSessionAsync(token)) { await session.CreateContainerAsync("items", token); }

            // Act
            var results = await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(() => RunClientAsync(database, seed, client), token)));
            foreach (var pair in results.SelectMany(result => result)) { expected.Add(pair.Key, pair.Value); }

            // Assert
            await VerifyAsync(database);
            database.Coordinator.RunVersionPurgePass(token);
            await VerifyAsync(database);
            database.Coordinator.GetOpenContexts().ShouldBeEmpty();
        }
        await using var reopened = BlobDatabaseEngine.Create("parallel-writers", Quiet(strategy));
        await VerifyAsync(await reopened.OpenDatabaseAsync("db", token));

        async Task<Dictionary<string, byte[]>> RunClientAsync(BlobDatabase database, int run, int client)
        {
            var random = new Random((run * 100) + client);
            var own = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            await using var session = await database.CreateSessionAsync(token);
            var items = await session.GetContainerAsync("items", token);
            for (int step = 0; step < steps; step++)
            {
                var pending = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
                var transaction = random.Next(3) == 0 ? await session.BeginTransactionAsync(token) : null;
                try
                {
                    for (int change = transaction is null ? 1 : random.Next(1, 5); change > 0; change--)
                    {
                        if (random.Next(4) == 0)
                        {
                            // The content of a shared name says which of its writers was the last.
                            await WriteAsync(items, "shared-" + random.Next(3), (client * steps) + step, random.Next(1, 20_000), token);
                            continue;
                        }
                        string name = $"client-{client}-{random.Next(8)}";
                        if (random.Next(4) == 0)
                        {
                            await items.DeleteAsync(name, token);
                            pending[name] = null;
                            continue;
                        }
                        var content = Content(random.Next(), random.Next(0, 30_000));
                        await using (var stream = await items.OpenWriteAsync(name, cancellationToken: token)) { await stream.WriteAsync(content, token); }
                        pending[name] = content;
                    }
                    if (transaction is not null && random.Next(4) == 0)
                    {
                        await transaction.RollbackAsync(token);
                        continue;
                    }
                    if (transaction is not null) { await transaction.CommitAsync(token); }
                }
                catch (DatabaseTransactionAbortedException error)
                {
                    // Another client changed a shared name first, or two transactions waited for each other.
                    if (transaction is not null) { await transaction.RollbackAsync(token); }
                    else { error.ShouldNotBeOfType<DatabaseTransactionDeadlockException>(); }
                    continue;
                }
                foreach (var (name, content) in pending)
                {
                    if (content is null) { own.Remove(name); }
                    else { own[name] = content; }
                }
            }
            return own;
        }

        async Task VerifyAsync(BlobDatabase database)
        {
            await using var session = await database.CreateSessionAsync(token);
            var items = await session.GetContainerAsync("items", token);
            var names = await NamesAsync(items, token);
            names.Where(name => !name.StartsWith("shared-", StringComparison.Ordinal)).ShouldBe(expected.Keys.Order(StringComparer.Ordinal));
            foreach (var (name, content) in expected) { (await ReadAsync(items, name, token)).AsSpan().SequenceEqual(content).ShouldBeTrue(name); }
            foreach (string name in names.Where(name => name.StartsWith("shared-", StringComparison.Ordinal)))
            {
                // One writer's bytes from the first to the last: the checksum of the content agrees too.
                var content = await ReadAsync(items, name, token);
                Enumerable.Range(0, clients * steps).Any(source => Content(source, content.Length).AsSpan().SequenceEqual(content)).ShouldBeTrue(name);
            }
        }
    }

    private static BlobDatabaseEngineOptions Quiet(FaultInjectingJournalStorageStrategy strategy) => new()
    {
        StorageStrategy = strategy,
        CheckpointInterval = TimeSpan.FromHours(1),
        PageWriteBackInterval = TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1),
    };

    private static byte[] Content(int seed, int length)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    private static async Task WriteAsync(BlobContainer container, string name, int seed, int length, CancellationToken token)
    {
        await using var stream = await container.OpenWriteAsync(name, cancellationToken: token);
        await stream.WriteAsync(Content(seed, length), token);
    }

    private static async Task<byte[]> ReadAsync(BlobContainer container, string name, CancellationToken token)
    {
        await using var stream = await container.OpenReadAsync(name, token);
        using var content = new MemoryStream();
        await stream.CopyToAsync(content, token);
        return content.ToArray();
    }

    private static async Task<List<string>> NamesAsync(BlobContainer container, CancellationToken token)
    {
        var names = new List<string>();
        await foreach (var blob in container.GetBlobsAsync(cancellationToken: token)) { names.Add(blob.Name); }
        return names;
    }

    private static async Task<List<string>> ListContainersAsync(BlobDatabaseSession session, CancellationToken token)
    {
        var names = new List<string>();
        await foreach (var container in session.GetContainersAsync(token)) { names.Add(container.Name); }
        return names;
    }
}

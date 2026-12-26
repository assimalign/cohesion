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
/// A change outside an explicit transaction, or in a read-committed one, looks at its blob or container once it
/// holds the lock. It sees what the writer it waited for left behind, so it goes on and is never refused for it.
/// </summary>
public sealed class BlobSingleWriteTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Single write: a change decides by what the writer it waited for left behind")]
    [InlineData("replace", "upload", null)]
    [InlineData("replace", "create", "CB03002")]
    [InlineData("replace", "delete", null)]
    [InlineData("insert", "upload", null)]
    [InlineData("insert", "create", "CB03002")]
    [InlineData("insert", "delete", null)]
    [InlineData("delete", "upload", null)]
    [InlineData("delete", "create", null)]
    [InlineData("delete", "delete", null)]
    public async Task Write_BlobOfAnotherWriter_ShouldSeeItsCommitAsync(string change, string write, string? expectedCode)
    {
        foreach (bool explicitTransaction in new[] { false, true })
        {
            // Arrange: the first writer holds the blob, and the second one waits for it.
            var token = TestTimeout.Token(30);
            await using var engine = BlobDatabaseEngine.Create("single-writes", new());
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var first = await database.CreateSessionAsync(token);
            await using var second = await database.CreateSessionAsync(token);
            var items = await first.CreateContainerAsync("items", token);
            if (change != "insert") { await WriteAsync(items, "one", 1, token); }
            var waiting = await second.GetContainerAsync("items", token);
            await using var holder = await first.BeginTransactionAsync(token);
            if (change == "delete") { await items.DeleteAsync("one", token); }
            else { await WriteAsync(items, "one", 2, token); }
            var left = await items.GetPropertiesAsync("one", token);
            await using var transaction = explicitTransaction ? await second.BeginTransactionAsync(IsolationLevel.ReadCommitted, token) : null;

            // Act
            bool? deleted = null;
            var pending = ChangeAsync();
            bool waited = !pending.IsCompleted;
            await holder.CommitAsync(token);
            var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));
            if (transaction is not null)
            {
                if (failure is null) { await transaction.CommitAsync(token); }
                else { await transaction.RollbackAsync(token); }
            }

            // Assert
            waited.ShouldBeTrue();
            var stored = await items.GetPropertiesAsync("one", token);
            if (expectedCode is not null)
            {
                failure.ShouldBeOfType<DatabaseException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(expectedCode);
                stored.ShouldNotBeNull().ETag.ShouldBe(left!.Value.ETag);
            }
            else
            {
                failure.ShouldBeNull();
                if (write == "delete") { stored.ShouldBeNull(); }
                else
                {
                    (await ReadAsync(items, "one", token)).ShouldBe(Content(3));
                    if (left is not null) { stored.ShouldNotBeNull().CreatedAt.ShouldBe(left.Value.CreatedAt); }
                }
            }
            deleted.ShouldBe(write == "delete" ? change != "delete" : null);

            async Task ChangeAsync()
            {
                if (write == "delete") { deleted = await waiting.DeleteAsync("one", token); }
                else { await WriteAsync(waiting, "one", 3, token, overwrite: write == "upload"); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Single write: a container that another writer created or replaced is seen after the wait")]
    [InlineData("create", "create", "CB03001")]
    [InlineData("replace", "upload", "CB09001")]
    [InlineData("replace", "drop", null)]
    [InlineData("fill", "drop", null)]
    [InlineData("create", "declare", null)]
    public async Task Change_ContainerOfAnotherWriter_ShouldSeeItsCommitAsync(string change, string write, string? expectedCode)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("single-writes", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        BlobContainer? waiting = null;
        if (change != "create")
        {
            await first.CreateContainerAsync("items", token);
            waiting = await second.GetContainerAsync("items", token);
        }
        await using var holder = await first.BeginTransactionAsync(token);
        if (change == "replace") { await first.DropContainerAsync("items", token); }
        var items = change == "fill" ? await first.GetContainerAsync("items", token) : await first.CreateContainerAsync("items", token);
        await WriteAsync(items, "one", 1, token);

        // Act
        var pending = write switch
        {
            "create" => second.CreateContainerAsync("items", token).AsTask(),
            "upload" => WriteAsync(waiting!, "two", 2, token),
            "declare" => database.ProvisionContainersAsync(new HashSet<string> { "items", "declared" }, token).AsTask(),
            _ => second.DropContainerAsync("items", token).AsTask(),
        };
        bool waited = !pending.IsCompleted;
        await holder.CommitAsync(token);
        var failure = await Record.ExceptionAsync(() => pending.WaitAsync(token));

        // Assert: a drop takes the new blobs with it, and a declaration takes the new container over with its blobs.
        waited.ShouldBeTrue();
        if (expectedCode is null) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<DatabaseException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(expectedCode); }
        var names = new List<string>();
        await foreach (var container in second.GetContainersAsync(token)) { names.Add(container.Name); }
        names.ShouldBe(write switch { "drop" => [], "declare" => ["declared", "items"], _ => ["items"] });
        if (write != "drop") { (await ReadAsync(await second.GetContainerAsync("items", token), "one", token)).ShouldBe(Content(1)); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob] - Single write: an older transaction replaces what a younger one wrote, and each snapshot keeps its own content")]
    public async Task Write_BlobOfAYoungerTransaction_ShouldKeepEachSnapshotAsync()
    {
        // Arrange: the transaction has the lower sequence, and the blob it replaces the higher one.
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("single-writes", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writing = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await using var before = await database.CreateSessionAsync(token);
        await using var between = await database.CreateSessionAsync(token);
        var items = await other.CreateContainerAsync("items", token);
        await WriteAsync(items, "one", 1, token);
        var own = await writing.GetContainerAsync("items", token);
        await using var older = await writing.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var reading = await before.BeginTransactionAsync(token);
        var seenBefore = await before.GetContainerAsync("items", token);
        await WriteAsync(items, "one", 2, token);
        await using var readingLater = await between.BeginTransactionAsync(token);
        var seenBetween = await between.GetContainerAsync("items", token);

        // Act
        await WriteAsync(own, "one", 3, token);
        await older.CommitAsync(token);
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        (await ReadAsync(seenBefore, "one", token)).ShouldBe(Content(1));
        (await ReadAsync(seenBetween, "one", token)).ShouldBe(Content(2));
        (await ReadAsync(items, "one", token)).ShouldBe(Content(3));
        await reading.CommitAsync(token);
        await readingLater.CommitAsync(token);
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        (await ReadAsync(items, "one", token)).ShouldBe(Content(3));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Single write: many clients that write one blob all go through")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_ManyClientsOneBlob_ShouldNeverBeRefusedAsync(bool explicitTransaction)
    {
        // Arrange
        const int clients = 8;
        const int writes = 40;
        var token = TestTimeout.Token(60);
        await using var engine = BlobDatabaseEngine.Create("single-writes", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var check = await database.CreateSessionAsync(token);
        var items = await check.CreateContainerAsync("items", token);

        // Act: every client also deletes the blob between its uploads.
        await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(async () =>
        {
            await using var session = await database.CreateSessionAsync(token);
            var own = await session.GetContainerAsync("items", token);
            for (int write = 0; write < writes; write++)
            {
                await using var transaction = explicitTransaction ? await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, token) : null;
                if (write % 10 == client) { await own.DeleteAsync("one", token); }
                await WriteAsync(own, "one", (client * writes) + write, token);
                if (transaction is not null) { await transaction.CommitAsync(token); }
            }
        }, token)));

        // Assert: the blob is the last upload of one of the clients, whole.
        var stored = await ReadAsync(items, "one", token);
        Enumerable.Range(0, clients).Count(client => Content((client * writes) + writes - 1).AsSpan().SequenceEqual(stored)).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob] - Single write: of many clients that create one blob one wins, and the others learn that it exists")]
    public async Task OpenWriteAsync_ManyClientsCreateOneBlob_ShouldHaveOneWinnerAsync()
    {
        // Arrange
        const int clients = 8;
        const int blobs = 25;
        var token = TestTimeout.Token(60);
        await using var engine = BlobDatabaseEngine.Create("single-writes", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var check = await database.CreateSessionAsync(token);
        var items = await check.CreateContainerAsync("items", token);

        // Act
        var codes = await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(async () =>
        {
            List<string?> own = [];
            await using var session = await database.CreateSessionAsync(token);
            var container = await session.GetContainerAsync("items", token);
            for (int blob = 0; blob < blobs; blob++)
            {
                try
                {
                    await WriteAsync(container, "blob-" + blob, client, token, overwrite: false);
                    own.Add(null);
                }
                catch (DatabaseException error) { own.Add(error.Diagnostics.ShouldHaveSingleItem().Code); }
            }

            return own;
        }, token)));

        // Assert
        for (int blob = 0; blob < blobs; blob++)
        {
            var outcomes = codes.Select(own => own[blob]).ToList();
            outcomes.Count(code => code is null).ShouldBe(1);
            outcomes.Count(code => code == "CB03002").ShouldBe(clients - 1);
            (await ReadAsync(items, "blob-" + blob, token)).ShouldBe(Content(outcomes.IndexOf(null)));
        }
    }

    private static byte[] Content(int seed)
    {
        var random = new Random(seed);
        var content = new byte[random.Next(1, 20_000)];
        random.NextBytes(content);
        return content;
    }

    private static async Task WriteAsync(BlobContainer container, string name, int seed, CancellationToken token, bool overwrite = true)
    {
        await using var stream = await container.OpenWriteAsync(name, new() { Overwrite = overwrite }, token);
        await stream.WriteAsync(Content(seed), token);
    }

    private static async Task<byte[]> ReadAsync(BlobContainer container, string name, CancellationToken token)
    {
        await using var stream = await container.OpenReadAsync(name, token);
        using var content = new MemoryStream();
        await stream.CopyToAsync(content, token);
        return content.ToArray();
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Storage;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Database.Blob.Tests;

/// <summary>
/// Every change of the storage is a turn at one gate that all writers of a database share. An upload stores up
/// to 16 chunks in one turn, and its last chunks go with the catalog record, so a small upload, a replacement
/// and a delete are one turn each. What the turns hold together is stored together or not at all.
/// </summary>
public sealed class BlobWritePathTests
{
    private const int chunk = BlobChunkCodec.PayloadSize;

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Write path: an upload, a replacement and a delete change the storage as seldom as they can")]
    [InlineData(0, 1, 1, 1)]
    [InlineData(10, 1, 1, 1)]
    [InlineData(chunk - 1, 1, 1, 1)]
    [InlineData(chunk, 2, 2, 1)]
    [InlineData((16 * chunk) - 1, 2, 2, 1)]
    [InlineData((16 * chunk) + 1, 2, 3, 2)]
    [InlineData((33 * chunk) + 1, 4, 6, 3)]
    public async Task Write_OfContentInOneCall_ShouldBeInAsFewStorageChangesAsPossibleAsync(int length, int upload, int replacement, int delete)
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("write-path", Quiet(new()));
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateContainerAsync("items", token);
        var content = Content(length, 1);

        // Act
        int uploads = await CountChangesAsync(database, () => WriteAsync(items, "one", content, token));
        int replacements = await CountChangesAsync(database, () => WriteAsync(items, "one", content, token));
        byte[] stored = await ReadAsync(items, "one", token);
        int deletes = await CountChangesAsync(database, () => items.DeleteAsync("one", token).AsTask());

        // Assert
        (uploads, replacements, deletes).ShouldBe((upload, replacement, delete));
        stored.ShouldBe(content);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob] - Write path: a transaction of small uploads changes the storage once for each of them")]
    public async Task CommitAsync_FiftySmallUploads_ShouldChangeTheStorageOncePerUploadAsync()
    {
        // Arrange
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("write-path", Quiet(new()));
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateContainerAsync("items", token);

        // Act
        int changes = await CountChangesAsync(database, async () =>
        {
            await using var transaction = await session.BeginTransactionAsync(token);
            for (int i = 0; i < 50; i++) { await WriteAsync(items, "item-" + i, Content(200, i), token); }
            await transaction.CommitAsync(token);
        });

        // Assert
        changes.ShouldBe(50);
        (await NamesAsync(items, token)).Count.ShouldBe(50);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Write path: content of every length survives a replacement, a rollback, a purge and a restart")]
    [InlineData(int.MaxValue, false)]
    [InlineData(5_000, false)]
    [InlineData(chunk, false)]
    [InlineData((3 * chunk) + 100, false)]
    [InlineData(5_000, true)]
    [InlineData((20 * chunk) + 7, true)]
    public async Task Write_LengthsAroundTheChunksOfABracket_ShouldKeepExactlyTheCommittedContentAsync(int writeSize, bool flushes)
    {
        // Arrange
        int[] lengths = [0, 1, chunk - 1, chunk, chunk + 1, (15 * chunk) + 3, 16 * chunk, (16 * chunk) + 1, 17 * chunk, 32 * chunk, (33 * chunk) + 5];
        var token = TestTimeout.Token(60);
        var strategy = new FaultInjectingJournalStorageStrategy();
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        await using var engine = BlobDatabaseEngine.Create("write-path", Quiet(strategy));
        var database = await engine.CreateDatabaseAsync("db", token);
        await using (var session = await database.CreateSessionAsync(token))
        {
            var items = await session.CreateContainerAsync("items", token);
            for (int i = 0; i < lengths.Length; i++)
            {
                await WriteAsync(items, "kept-" + i, Content(lengths[i], i), token, writeSize, flushes);
                await WriteAsync(items, "replaced-" + i, Content(lengths[^(i + 1)], i + 20), token, writeSize, flushes);
                await WriteAsync(items, "deleted-" + i, Content(lengths[i], i + 40), token, writeSize, flushes);
                expected["kept-" + i] = Content(lengths[i], i);
                expected["replaced-" + i] = Content(lengths[i], i + 60);
            }

            // Act
            for (int i = 0; i < lengths.Length; i++)
            {
                await WriteAsync(items, "replaced-" + i, Content(lengths[i], i + 60), token, writeSize, flushes);
                (await items.DeleteAsync("deleted-" + i, token)).ShouldBeTrue();
            }
            await using (var transaction = await session.BeginTransactionAsync(token))
            {
                for (int i = 0; i < lengths.Length; i++)
                {
                    await WriteAsync(items, "kept-" + i, Content(lengths[^(i + 1)], i + 80), token, writeSize, flushes);
                    await WriteAsync(items, "rolled-" + i, Content(lengths[i], i + 100), token, writeSize, flushes);
                    (await items.DeleteAsync("replaced-" + i, token)).ShouldBeTrue();
                    (await items.DeleteAsync("rolled-" + i, token)).ShouldBeTrue();
                }
                await transaction.RollbackAsync(token);
            }
        }

        // Assert: the purge removes what no reader sees, and the chunks of the committed content are all that stays.
        await VerifyAsync(database);
        database.Coordinator.RunVersionPurgePass(token);
        await VerifyAsync(database);
        int chunks = expected.Values.Sum(content => content.Chunk(flushes ? writeSize : int.MaxValue).Sum(piece => (piece.Length + chunk - 1) / chunk));
        CountContentRecords(database).ShouldBe(chunks);
        database.DataStorage.WriteAheadJournal.Flush(forceDurable: false);
        strategy.CopyDatabase("db", "image");
        var image = await engine.OpenDatabaseAsync("image", token);
        await VerifyAsync(image);
        image.Coordinator.RunVersionPurgePass(token);
        CountContentRecords(image).ShouldBe(chunks);

        async Task VerifyAsync(BlobDatabase opened)
        {
            await using var session = await opened.CreateSessionAsync(token);
            var items = await session.GetContainerAsync("items", token);
            (await NamesAsync(items, token)).ShouldBe(expected.Keys.Order(StringComparer.Ordinal));
            foreach (var (name, content) in expected) { (await ReadAsync(items, name, token)).AsSpan().SequenceEqual(content).ShouldBeTrue(name); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Write path: the drop of a container takes the content of its blobs along, or nothing")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DropContainerAsync_BlobsOfEveryLength_ShouldRemoveAllOfTheirContentAsync(bool commits)
    {
        // Arrange
        int[] lengths = [0, 10, chunk + 1, 16 * chunk, (33 * chunk) + 5];
        var token = TestTimeout.Token(30);
        await using var engine = BlobDatabaseEngine.Create("write-path", Quiet(new()));
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateContainerAsync("items", token);
        foreach (int length in lengths) { await WriteAsync(items, "item-" + length, Content(length, length), token); }
        int before = CountContentRecords(database);

        // Act
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.DropContainerAsync("items", token);
        if (commits) { await transaction.CommitAsync(token); }
        else { await transaction.RollbackAsync(token); }
        database.Coordinator.RunVersionPurgePass(token);

        // Assert
        before.ShouldBe(0 + 1 + 2 + 16 + 34);
        CountContentRecords(database).ShouldBe(commits ? 0 : before);
        if (commits) { return; }
        foreach (int length in lengths) { (await ReadAsync(items, "item-" + length, token)).AsSpan().SequenceEqual(Content(length, length)).ShouldBeTrue(); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Write path: a change that fails half-way leaves none of its chunks")]
    [InlineData("upload")]
    [InlineData("replace")]
    [InlineData("delete")]
    public async Task Write_LedgerFullWithinTheChange_ShouldLeaveNothingOfTheTransactionAsync(string change)
    {
        // Arrange: the ledger of a transaction takes `room` chunks, one location for each of them.
        var token = TestTimeout.Token(60);
        var options = Quiet(new());
        options.UndoLedgerLimit = 16 * 1024;
        await using var engine = BlobDatabaseEngine.Create("write-path", options);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateContainerAsync("items", token);
        await WriteAsync(items, "one", Content(40 * chunk, 1), token);
        int room = 0;
        await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var stream = await items.OpenWriteAsync("measured", cancellationToken: token);
            for (var piece = Content(1, 1); ; room++)
            {
                await stream.WriteAsync(piece, token);
                await stream.FlushAsync(token);
            }
        });
        int before = CountContentRecords(database);
        int failed = 0, stored = 0;

        // Act: each step leaves the change seven chunks less, so the ledger is full at its end first and then ever earlier.
        // Every bracket of the change has more chunks than that, so none of them is left out.
        for (int earlier = room - 100; earlier < room; earlier += 7)
        {
            await using var transaction = await session.BeginTransactionAsync(token);
            await WriteAsync(items, "earlier", Content(earlier * chunk, 2), token);
            var failure = await Record.ExceptionAsync(() => change switch
            {
                "upload" => WriteAsync(items, "two", Content((40 * chunk) + 1, 3), token),
                "replace" => WriteAsync(items, "one", Content((20 * chunk) + 1, 3), token),
                _ => items.DeleteAsync("one", token).AsTask(),
            });
            await transaction.RollbackAsync(token);

            // Assert
            if (failure is null) { stored++; }
            else
            {
                failed++;
                failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB05001");
            }
            CountContentRecords(database).ShouldBe(before, $"{earlier} chunks earlier");
            (await NamesAsync(items, token)).ShouldBe(["one"]);
        }
        (await ReadAsync(items, "one", token)).AsSpan().SequenceEqual(Content(40 * chunk, 1)).ShouldBeTrue();
        stored.ShouldBeGreaterThan(0);
        failed.ShouldBeGreaterThan(5);
    }

    // The storage commits once for each of its changes, and once more for the transaction above them.
    private static async Task<int> CountChangesAsync(BlobDatabase database, Func<Task> change)
    {
        long before = database.DataStorage.WriteAheadJournal.LastLsn;
        await change();
        return database.DataStorage.WriteAheadJournal.ReadAll().Count(record => record.Lsn > before && record.Type == JournalRecordType.CommitTransaction) - 1;
    }

    private static int CountContentRecords(BlobDatabase database)
    {
        int count = 0;
        using var records = database.DataStorage.GetUnitIterator(BlobStorage.ContentOwner);
        while (records.MoveNext()) { count++; }
        return count;
    }

    private static BlobDatabaseEngineOptions Quiet(FaultInjectingJournalStorageStrategy strategy) => new()
    {
        StorageStrategy = strategy,
        CheckpointInterval = TimeSpan.FromHours(1),
        PageWriteBackInterval = TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1),
    };

    private static byte[] Content(int length, int seed)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    private static async Task WriteAsync(BlobContainer container, string name, byte[] content, CancellationToken token, int writeSize = int.MaxValue, bool flushes = false)
    {
        await using var stream = await container.OpenWriteAsync(name, cancellationToken: token);
        for (int offset = 0; offset < content.Length; offset += Math.Min(writeSize, content.Length - offset))
        {
            await stream.WriteAsync(content.AsMemory(offset, Math.Min(writeSize, content.Length - offset)), token);
            if (flushes) { await stream.FlushAsync(token); }
        }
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
}

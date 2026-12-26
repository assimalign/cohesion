using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A full-text index build moves its sorted input to temporary files when the statement's memory
/// budget refuses it. The index must be the one that a build in memory stores.
/// </summary>
[Collection("Document index concurrency")]
public sealed class DocumentPostingBuildSpillTests : IDisposable
{
    private const string onePath = "ON items(title) USING FTS";
    private const string threePaths = "ON items(title,tags,data.body) USING FTS WITH {\"analyzer\":\"english\"}";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "cohesion-doc-posting-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_temp)) { Directory.Delete(_temp, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Posting build: Should store the same index wherever the budget is used up")]
    [InlineData(onePath)]
    [InlineData(threePaths)]
    public async Task CreateIndex_EveryRefusalPoint_ShouldStoreTheSameIndex(string definition)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("posting-refusals", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 300);
        await session.ExecuteAsync("CREATE INDEX ix " + definition);
        var expected = await EntriesAsync(database, "ix");
        expected.Count.ShouldBeGreaterThan(900);
        await session.ExecuteAsync("DROP INDEX ix ON items");
        using var space = StorageTempSpace.Create(_temp, null, () => 0);
        database.Catalog.TempSpace = space;
        int spilled = 0, inMemory = 0;

        for (int budget = 340_000; budget < 1_200_000; budget += 20_001)
        {
            database.Catalog.IndexBuildMemoryBudget = budget;
            bool files = false;
            database.Catalog.AfterIndexRetirementMutation = stage => files |= stage == "build-chunk-start" && FileCount() != 0;

            // Act
            try { await session.ExecuteAsync("CREATE INDEX ix " + definition); }
            finally { database.Catalog.AfterIndexRetirementMutation = null; }

            // Assert
            (await EntriesAsync(database, "ix")).ShouldBe(expected, $"{budget} bytes");
            FileCount().ShouldBe(0);
            spilled += files ? 1 : 0;
            inMemory += files ? 0 : 1;
            await session.ExecuteAsync("DROP INDEX ix ON items");
        }
        spilled.ShouldBeGreaterThan(5);
        inMemory.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Posting build: Should refuse a budget that has no room for the entries and the least sort")]
    public async Task CreateIndex_NoRoomForSort_ShouldRefuse()
    {
        // Arrange: the workspace of the build takes 192 KiB, and a sort at least 64 KiB.
        await using var engine = DocumentDatabaseEngine.Create("posting-least", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 300);
        using var space = StorageTempSpace.Create(_temp, null, () => 0);
        database.Catalog.TempSpace = space;

        for (int budget = 150_000; budget <= 262_143; budget += 8_000)
        {
            database.Catalog.IndexBuildMemoryBudget = budget;

            // Act
            var refusal = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("CREATE INDEX ix " + onePath));

            // Assert
            refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018", $"{budget} bytes");
            FileCount().ShouldBe(0);
        }
        database.IsOffline.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Posting build: Should give the memory of the entries to a document that needs it")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateIndex_LargeDocumentAfterMany_ShouldNeedTemporarySpace(bool temporarySpace)
    {
        // Arrange: the entries fit in the budget and so does the large document, but not together.
        await using var engine = DocumentDatabaseEngine.Create("posting-large", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        for (int i = 0; i < 300; i++) { await PutAsync(session, collection, $"d{i:D3}", $"{{\"title\":\"one two three four w{i}\"}}"); }
        string large = string.Join(' ', Enumerable.Range(0, 400).Select(i => $"large{i}"));
        await PutAsync(session, collection, "z", $"{{\"title\":\"{large}\"}}");
        using var space = StorageTempSpace.Create(_temp, null, () => 0);
        database.Catalog.TempSpace = temporarySpace ? space : null;
        database.Catalog.IndexBuildMemoryBudget = 800_000;

        // Act
        var build = async () => await session.ExecuteAsync("CREATE INDEX ix " + onePath);

        // Assert
        if (temporarySpace)
        {
            await build();
            (await EntriesAsync(database, "ix")).Count.ShouldBe(1 + 300 * 5 + 400);
            FileCount().ShouldBe(0);
            return;
        }
        (await Should.ThrowAsync<DatabaseException>(build)).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        await session.ExecuteAsync("DELETE FROM items d WHERE META(d).id < 'd200'");
        await session.ExecuteAsync("CREATE INDEX ix " + onePath);
        (await EntriesAsync(database, "ix")).Count.ShouldBe(1 + 100 * 5 + 400);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Posting build: Should release files, memory and pages when it fails after a spill")]
    [InlineData("cancel")]
    [InlineData("quota")]
    public async Task CreateIndex_FailureAfterSpill_ShouldLeaveNothing(string failure)
    {
        // Arrange: a canceled build stops between two batches, a refused one at the limit of the space.
        await using var engine = DocumentDatabaseEngine.Create("posting-failure", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 600);
        using var space = StorageTempSpace.Create(_temp, failure == "quota" ? 65_536 : null, () => 0);
        database.Catalog.TempSpace = space;
        database.Catalog.IndexBuildMemoryBudget = 400_000;
        using var stop = new CancellationTokenSource();
        ulong owner = 0;
        int files = 0;
        database.Catalog.IndexBuildStarted += id => owner = id;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (failure == "cancel" && stage == "build-chunk") { files = FileCount(); stop.Cancel(); }
        };

        // Act
        try
        {
            if (failure == "cancel")
            {
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await session.ExecuteAsync("CREATE INDEX ix " + threePaths, cancellationToken: stop.Token));
                files.ShouldBeGreaterThan(0);
            }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("CREATE INDEX ix " + threePaths));
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
                error.Message.ShouldContain("temporary");
            }
        }
        finally { database.Catalog.AfterIndexRetirementMutation = null; }

        // Assert
        FileCount().ShouldBe(0);
        database.IsOffline.ShouldBeFalse();
        for (int pass = 0; pass < 8; pass++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        database.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
        await session.ExecuteAsync("DELETE FROM items d WHERE META(d).id > 'd020'");
        await session.ExecuteAsync("CREATE INDEX ix " + threePaths);
        (await EntriesAsync(database, "ix")).Count.ShouldBeGreaterThan(50);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Posting build: Should sort in the temporary space of an engine with files and answer searches")]
    public async Task CreateIndex_EngineWithFiles_ShouldSortInItsTemporarySpace()
    {
        // Arrange
        string folder = Path.Combine(_temp, ".cohesion-temp", "document");
        var oracle = new DocumentSearchOracle(TextAnalyzer.English, "title", "tags", "data.body");
        await using var engine = DocumentDatabaseEngine.Create("posting-files", new() { RootPath = _temp });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 600, oracle);
        int files = 0;
        database.Catalog.IndexBuildMemoryBudget = 600_000;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "build-chunk-start") { files = Math.Max(files, Directory.GetFiles(folder, "*.ctmp").Length); }
        };

        // Act
        try { await session.ExecuteAsync("CREATE INDEX ix " + threePaths); }
        finally { database.Catalog.AfterIndexRetirementMutation = null; }

        // Assert
        files.ShouldBeGreaterThan(0);
        Directory.GetFiles(folder, "*.ctmp").ShouldBeEmpty();
        foreach (string text in new[] { "w1", "w1é*", "+w2 -w3", "tags:w4", "\"w5 w6\" OR data.body:w7", "missing" })
        { await DocumentSearchTests.CheckAsync(session, oracle, text); }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Posting build: Should lend the memory that is left until the build ends")]
    public void TryReserve_BudgetInUse_ShouldRefuseAndReleaseAtTheEnd()
    {
        // Arrange
        var memory = new IndexBuildBudget(10_000, CancellationToken.None, limit => new InvalidOperationException(limit.ToString()));
        memory.Charge(1_000);
        var input = new DocumentPostingBuildInput(memory, null, CancellationToken.None);
        input.AddDocument(7, 1);
        input.Complete();
        long free = memory.Free;

        // Act
        bool refused = input.TryReserve(free + 1);
        bool taken = input.TryReserve(free);
        bool more = input.TryReserve(1);

        // Assert
        free.ShouldBeInRange(1, 8_999);
        refused.ShouldBeFalse();
        taken.ShouldBeTrue();
        more.ShouldBeFalse();
        memory.Free.ShouldBe(0);
        input.Dispose();
        memory.Free.ShouldBe(9_000);
    }

    private int FileCount() => Directory.Exists(_temp) ? Directory.GetFiles(_temp, "*.ctmp").Length : 0;

    // Some documents have no text, some words start with another word, and some take 180 bytes.
    private static async Task SeedAsync(DocumentDatabaseSession session, int count, DocumentSearchOracle? oracle = null)
    {
        var random = new Random(20261226);
        var collection = await session.CreateCollectionAsync("items");
        await using var transaction = await session.BeginTransactionAsync();
        for (int i = 0; i < count; i++)
        {
            string json = i % 41 == 0 ? "{\"n\":1}"
                : $"{{\"title\":{Text(9)},\"tags\":[{Text(2)},null,{Text(2)},7],\"data\":{{\"body\":{Text(i % 29 == 0 ? 60 : 6)}}}}}";
            string id = $"d{random.Next(1000):D3}x{i:D3}";
            oracle?.Put(id, json);
            await PutAsync(session, collection, id, json);
        }
        await transaction.CommitAsync();

        string Text(int length)
        {
            var words = Enumerable.Range(0, random.Next(1, length))
                .Select(_ => random.Next(12) == 0 ? "w1" + new string('é', random.Next(1, 90)) : "w" + random.Next(60));
            return $"\"{JsonEncodedText.Encode(string.Join(random.Next(9) == 0 ? "\0" : " ", words))}\"";
        }
    }

    private static async Task PutAsync(DocumentDatabaseSession session, DocumentCollection collection, string id, string json)
        => await collection.PutAsync(session, id, Encoding.UTF8.GetBytes(json));

    // One line for each posting: its term, the document, the document's length and the positions.
    private static async Task<List<string>> EntriesAsync(DocumentDatabase database, string name)
    {
        var pin = await database.Coordinator.BeginSnapshotPinAsync(CancellationToken.None);
        try
        {
            var collection = database.Catalog.FindCollection("items", pin.Snapshot)!.Value;
            var posting = database.Catalog.ResolvePostings(database.Catalog.GetIndexes(collection.Id, pin.Snapshot).Single(index => index.Name == name));
            var entries = new List<string> { posting.GetCounters(IndexKey.FromUInt64(1)).ToString() };
            foreach (var term in posting.EnumerateTerms(IndexKeyRange.All, includeEmpty: true))
            {
                await using var cursor = posting.OpenCursor(pin.Snapshot, term);
                while (await cursor.MoveNextAsync(CancellationToken.None))
                {
                    ulong reference = cursor.CurrentEntryReference;
                    entries.Add($"{Convert.ToHexString(term.Encoded.Span)} {reference:X} " +
                        $"{posting.GetDocumentLength(pin.Snapshot, reference)} {Convert.ToHexString(cursor.CurrentPayload.Span)}");
                }
            }
            return entries;
        }
        finally { await database.Coordinator.RollbackAsync(pin, CancellationToken.None); }
    }
}

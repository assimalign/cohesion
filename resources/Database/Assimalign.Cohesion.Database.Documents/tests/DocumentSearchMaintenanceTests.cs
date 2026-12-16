using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSearchMaintenanceTests
{
    private static DocumentSearchOracle Initial()
    {
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        oracle.Put("a", """{"t":"old old"}""");
        oracle.Put("b", """{"t":"erase"}""");
        return oracle;
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search sees each session's snapshot, savepoint and transaction undo")]
    public async Task Execute_SearchDuringWrites_ShouldUsePinnedVersions()
    {
        await using var engine = DocumentDatabaseEngine.Create("visibility", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        var items = await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{t:'old old'}),('b',{t:'erase'})");
        var initial = Initial();
        var updated = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        updated.Put("a", """{"t":"fresh"}""");
        updated.Put("c", """{"t":"fresh fresh"}""");
        const string query = "old OR erase OR fresh";
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await DocumentSearchTests.CheckAsync(reader, initial, query);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            await using var transaction = await writer.BeginTransactionAsync();
            await writer.ExecuteAsync("SAVEPOINT keep");
            await ChangeAsync();
            await DocumentSearchTests.CheckAsync(writer, updated, query);
            await DocumentSearchTests.CheckAsync(reader, initial, query);
            await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT keep");
            await DocumentSearchTests.CheckAsync(writer, initial, query);
            await ChangeAsync();
            if (attempt == 0)
            {
                await transaction.RollbackAsync();
                await DocumentSearchTests.CheckAsync(writer, initial, query);
            }
            else { await transaction.CommitAsync(); }
        }
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        await DocumentSearchTests.CheckAsync(reader, initial, query);
        await pin.CommitAsync();
        await DocumentSearchTests.CheckAsync(reader, updated, query);
        await DocumentSearchTests.CheckAsync(writer, updated, query);

        // The raw cursor also catches stale postings hidden by the metadata check.
        await using var check = await reader.BeginTransactionAsync();
        var snapshot = check.Context.Snapshot;
        var metadata = database.Catalog.GetIndexes(database.Catalog.FindCollection("items", snapshot)!.Value.Id, snapshot).Single();
        foreach (string term in new[] { "old", "erase", "fresh" })
        {
            await using var scan = database.Catalog.ResolvePostings(metadata).OpenScan(snapshot, TextQuery.ParsePlain(TextAnalyzer.Simple, term));
            int visible = 0;
            while (await scan.MoveNextAsync()) { visible++; }
            visible.ShouldBe(updated.Evaluate(term).Count, term);
        }
        await check.RollbackAsync();

        async Task ChangeAsync()
        {
            (await writer.ExecuteAsync("UPDATE items d SET d.t='fresh' WHERE SEARCH(d,'old')")).AffectedCount.ShouldBe(1);
            (await writer.ExecuteAsync("DELETE FROM items d WHERE SEARCH(d,'erase')")).AffectedCount.ShouldBe(1);
            await items.PutAsync(writer, "c", """{"t":"fresh fresh"}"""u8.ToArray());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Replacement reindexes unchanged, absent and non-string fields and reverses a failed statement")]
    public async Task Put_ChangesAndFault_ShouldRestoreBothSides()
    {
        await using var engine = DocumentDatabaseEngine.Create("replacement", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var writer = await database.CreateSessionAsync();
        var items = await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        foreach (string json in new[] { """{"t":"old"}""", """{"t":"old","n":2}""", "{}", """{"t":"fresh"}""",
            """{"t":12}""", """{"t":["fresh",1]}""", """{"t":null}""", """{"t":"old"}""" })
        {
            await items.PutAsync(writer, "x", Encoding.UTF8.GetBytes(json));
            oracle.Put("x", json);
            await DocumentSearchTests.CheckAsync(writer, oracle, "old OR fresh");
        }
        int applied = 0;
        database.Catalog.AfterIndexPostingApplied = count =>
        { applied = count; if (count == 2) { throw new InvalidOperationException("injected posting fault"); } };
        try
        {
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await items.PutAsync(writer, "x", """{"t":"fresh"}"""u8.ToArray()));
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        applied.ShouldBe(2);
        await DocumentSearchTests.CheckAsync(writer, oracle, "old OR fresh");
        await DocumentSearchTests.CheckAsync(writer, oracle, "fresh");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Dropping a collection or full-text definition frees its exact owner after the pin")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Drop_PinnedOwner_ShouldReclaimEveryPage(bool collection)
    {
        await using var engine = DocumentDatabaseEngine.Create("retirement", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("library");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{t:'old old'}),('b',{t:'erase'})");
        await writer.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        var owner = database.DataStorage.GetIndexOwners(0).Single().OwnerId;
        int pages = database.DataStorage.GetOwnerIndexPageCount(owner);
        pages.ShouldBeGreaterThan(1);
        long before = database.Catalog.IndexOwnerPagesReclaimed;

        await writer.ExecuteAsync(collection ? "DROP COLLECTION items" : "DROP INDEX words ON items");
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(pages);
        await DocumentSearchTests.CheckAsync(reader, Initial(), "old OR erase");
        await pin.CommitAsync();
        for (int i = 0; i < 8; i++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }

        database.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
        (database.Catalog.IndexOwnerPagesReclaimed - before).ShouldBe((long)pages);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Concurrent sessions maintain a shared term through replacement and deletion")]
    public async Task Put_ConcurrentSessions_ShouldMatchAnIndependentRebuild()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = guard.Token;
        await using var engine = DocumentDatabaseEngine.Create("writers", new());
        var database = await engine.CreateDatabaseAsync("library", token);
        await using var reader = await database.CreateSessionAsync(token);
        await reader.CreateCollectionAsync("items", token);
        await reader.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS", cancellationToken: token);
        await Task.WhenAll(ChangeAsync("green"), ChangeAsync("blue"));

        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        foreach (string color in new[] { "green", "blue" })
        {
            for (int i = 0; i < 40; i++)
            {
                if (i % 3 != 0) { oracle.Put(color + i, Value(color, i % 2 == 0)); }
            }
        }
        await reader.ExecuteAsync("CREATE INDEX rebuilt ON items(t) USING FTS", cancellationToken: token);
        foreach (string query in new[] { "common", "common -blue", "\"common green\"", "old OR blue" })
        {
            await DocumentSearchTests.CheckAsync(reader, oracle, query, index: "words");
            await DocumentSearchTests.CheckAsync(reader, oracle, query, index: "rebuilt");
        }

        static string Value(string color, bool changed) => "{\"t\":\"common " + (changed ? color : "old") + "\"}";
        async Task ChangeAsync(string color)
        {
            await using var writer = await database.CreateSessionAsync(token);
            var items = (await writer.GetCollectionAsync("items", token)).ShouldNotBeNull();
            await Task.Yield();
            for (int i = 0; i < 40; i++)
            {
                string id = color + i;
                await items.PutAsync(writer, id, Encoding.UTF8.GetBytes(Value(color, false)), cancellationToken: token);
                if (i % 2 == 0)
                { await items.PutAsync(writer, id, Encoding.UTF8.GetBytes(Value(color, true)), cancellationToken: token); }
                if (i % 3 == 0) { await items.DeleteAsync(writer, id, cancellationToken: token); }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - UPDATE and DELETE test complete membership under OR and NOT")]
    public async Task Execute_CompoundWritePredicates_ShouldRetainNonmatchingCandidates()
    {
        await using var engine = DocumentDatabaseEngine.Create("targets", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{t:'old old'}),('b',{t:'erase'}),('c',{n:1}),('d',{})");
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var oracle = Initial();
        oracle.Put("c", """{"n":1}""");
        oracle.Put("d", "{}");
        var changed = oracle.Evaluate("old").Keys.Append("c").ToArray();
        var update = await session.ExecuteAsync("UPDATE items d SET d.t='fresh' WHERE SEARCH(d.t,'old') OR d.n=1");
        update.AffectedCount.ShouldBe((long)changed.Length);
        foreach (string id in changed) { oracle.Put(id, """{"t":"fresh"}"""); }
        await DocumentSearchTests.CheckAsync(session, oracle, "old OR fresh OR erase");
        var deleted = new[] { "a", "b", "c", "d" }.Except(oracle.Evaluate("fresh").Keys).ToArray();
        var delete = await session.ExecuteAsync("DELETE FROM items d WHERE NOT SEARCH(d,'fresh')");
        delete.AffectedCount.ShouldBe((long)deleted.Length);
        foreach (string id in deleted) { oracle.Remove(id); }
        await DocumentSearchTests.CheckAsync(session, oracle, "old OR fresh OR erase");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Schema ownership locks full-text definitions against session DDL")]
    public async Task Drop_SchemaOwnedIndex_ShouldRefuse()
    {
        await using var engine = DocumentDatabaseEngine.Create("ownership", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var collection = database.Catalog.FindCollection("items", context.Snapshot).ShouldNotBeNull();
        await database.Catalog.SaveCollectionAsync(collection with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "library" }, context);
        await database.Coordinator.CommitAsync(context);

        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync("DROP INDEX IF EXISTS words ON items"));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync("CREATE INDEX more ON items(t) USING FTS"));
    }
}

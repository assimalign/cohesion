using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSearchRecoveryTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Full-text publication covers every build chunk when unconfirmed journal bytes are lost")]
    public async Task Open_LostPostingTails_ShouldRecoverWithConstantFlushCount()
    {
        // Arrange
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = limit.Token;

        // Act
        int small = await BuildAsync(3);
        int large = await BuildAsync(130);

        // Assert
        large.ShouldBe(small);

        async Task<int> BuildAsync(int count)
        {
            var strategy = new FaultInjectingJournalStorageStrategy(durable: true) { LoseUnconfirmedJournalOnReopen = true };
            await using var engine = Create(strategy);
            var database = await engine.CreateDatabaseAsync("source", token);
            await using var session = await database.CreateSessionAsync(token);
            var items = await session.CreateCollectionAsync("items", token);
            var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
            for (int i = 0; i < count; i++)
            {
                string id = i.ToString("D3");
                const string json = """{"t":"red"}""";
                await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json), cancellationToken: token);
                oracle.Put(id, json);
            }
            const string ddl = "CREATE INDEX words ON items(t) USING FTS";
            database.Coordinator.Checkpoint(token);
            int flushes = 0, atRoot = 0, atInstallation = 0, atPublication = 0, images = 0;
            database.Catalog.AfterIndexRetirementMutation = stage =>
            {
                if (stage is not ("build-root" or "build-chunk" or "build-installed" or "build-published")) { return; }
                if (stage == "build-root") { atRoot = flushes; }
                if (stage == "build-installed") { atInstallation = flushes; }
                if (stage == "build-published") { atPublication = flushes; }

                // Drain to the file so that reopen must discard the unconfirmed tail.
                database.DataStorage.WriteAheadJournal.Flush(forceDurable: false);
                strategy.CopyDatabase("source", "image" + ++images);
            };
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () => flushes++;
            try { await session.ExecuteAsync(ddl, cancellationToken: token); }
            finally
            {
                FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null;
                database.Catalog.AfterIndexRetirementMutation = null;
            }
            strategy.CopyDatabase("source", "committed");
            images.ShouldBe(3 + (2 * count + 63) / 64);
            atRoot.ShouldBeGreaterThan(0);
            atInstallation.ShouldBe(atRoot);
            atPublication.ShouldBe(atInstallation + 1);
            flushes.ShouldBe(atPublication + 1);
            for (int i = 1; i <= images; i++)
            {
                await using var image = await engine.OpenDatabaseAsync("image" + i, token);
                await using var reader = await image.CreateSessionAsync(token);
                await DocumentSearchTests.RefuseAsync(reader, "SELECT * FROM items d WHERE SEARCH(d,'red')", "CD01058");
                for (int pass = 0; pass < 8; pass++) { image.Coordinator.RunVersionPurgePass(token); }
                image.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
                using var registrations = image.DataStorage.GetUnitIterator(1);
                registrations.MoveNext().ShouldBeFalse();
            }
            await using var complete = await engine.OpenDatabaseAsync("committed", token);
            await using var committed = await complete.CreateSessionAsync(token);
            await DocumentSearchTests.CheckAsync(committed, oracle, "red");
            return flushes;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Every posting build commit is either abandoned or completely visible after recovery")]
    public async Task Open_BuildBoundaries_ShouldRecoverDefinitionAndOwner()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = guard.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = Create(strategy);
        var database = await engine.CreateDatabaseAsync("source", token);
        await using var writer = await database.CreateSessionAsync(token);
        var items = await writer.CreateCollectionAsync("items", token);
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        for (int i = 0; i < 130; i++)
        {
            string id = i.ToString("D3");
            string json = "{\"t\":\"wide path" + id + "\"}";
            await items.PutAsync(writer, id, Encoding.UTF8.GetBytes(json), cancellationToken: token);
            oracle.Put(id, json);
        }
        database.Coordinator.Checkpoint(token);
        var stages = new List<string>();
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "build-chunk-start") { return; }
            stages.Add(stage);
            Capture(strategy, database, "phase" + stages.Count);
        };

        try { await writer.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS", cancellationToken: token); }
        finally { database.Catalog.AfterIndexRetirementMutation = null; }
        Capture(strategy, database, "committed");
        stages.ShouldBe(new[] { "build-root" }.Concat(Enumerable.Repeat("build-chunk", 7)).Concat(["build-installed", "build-published"]));
        for (int i = 1; i <= stages.Count; i++)
        {
            await using var image = await engine.OpenDatabaseAsync("phase" + i, token);
            await using var reader = await image.CreateSessionAsync(token);
            await DocumentSearchTests.RefuseAsync(reader, "SELECT * FROM items d WHERE SEARCH(d,'wide')", "CD01058");
            for (int pass = 0; pass < 8; pass++) { image.Coordinator.RunVersionPurgePass(token); }
            image.DataStorage.GetIndexOwners(0).ShouldBeEmpty(stages[i - 1]);
            using var registrations = image.DataStorage.GetUnitIterator(1);
            registrations.MoveNext().ShouldBeFalse();
        }
        await using var complete = await engine.OpenDatabaseAsync("committed", token);
        await using var session = await complete.CreateSessionAsync(token);
        await DocumentSearchTests.CheckAsync(session, oracle, "wide");
        await DocumentSearchTests.CheckAsync(session, oracle, "\"wide path129\"");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Crashes at posting changes, statement commit and logical commit recover one complete image")]
    public async Task Open_MaintenanceBoundaries_ShouldScrubAbandonedWrites()
    {
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = Create(strategy);
        var database = await engine.CreateDatabaseAsync("source");
        await using var writer = await database.CreateSessionAsync();
        await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{t:'old'}),('b',{t:'erase'})");
        await writer.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        database.Coordinator.Checkpoint(CancellationToken.None);
        var before = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        before.Put("a", """{"t":"old"}""");
        before.Put("b", """{"t":"erase"}""");
        var after = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        after.Put("a", """{"t":"fresh"}""");
        after.Put("c", """{"t":"added"}""");
        int captures = 0;
        await using var transaction = await writer.BeginTransactionAsync();
        database.Catalog.AfterIndexPostingApplied = _ => Capture(strategy, database, "write" + ++captures);

        try
        {
            await writer.ExecuteAsync("UPDATE items SET t='fresh' WHERE SEARCH(items,'old')");
            await writer.ExecuteAsync("DELETE FROM items WHERE SEARCH(items,'erase')");
            await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('c',{t:'added'})");
        }
        finally { database.Catalog.AfterIndexPostingApplied = null; }
        captures.ShouldBe(4);
        Capture(strategy, database, "pending");
        await transaction.CommitAsync();
        Capture(strategy, database, "committed");

        foreach (string name in new[] { "write1", "write2", "write3", "write4", "pending", "committed" })
        {
            await using var image = await engine.OpenDatabaseAsync(name);
            await using var reader = await image.CreateSessionAsync();
            foreach (string query in new[] { "old", "erase", "fresh", "added" })
            { await DocumentSearchTests.CheckAsync(reader, name == "committed" ? after : before, query); }
        }
    }

    private static void Capture(FaultInjectingJournalStorageStrategy strategy, DocumentDatabase database, string name)
    {
        database.DataStorage.WriteBackDirtyPages(int.MaxValue);
        database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
        strategy.CopyDatabase("source", name);
    }

    private static DocumentDatabaseEngine Create(FaultInjectingJournalStorageStrategy strategy)
        => DocumentDatabaseEngine.Create("recovery", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
}

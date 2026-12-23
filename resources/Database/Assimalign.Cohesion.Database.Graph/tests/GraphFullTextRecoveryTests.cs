using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphFullTextRecoveryTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Full-text publication covers every build chunk when unconfirmed journal bytes are lost")]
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
            var options = GraphTextIndexTests.Quiet();
            options.StorageStrategy = strategy;
            await using var engine = GraphDatabaseEngine.Create("tails", options);
            var database = await engine.CreateDatabaseAsync("source", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, count)) +
                "] INSERT (:N {p:'red',k:k})", cancellationToken: token);
            ulong owner = 0;
            database.Store.IndexBuildStarted += id => owner = id;
            const string ddl = "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
            database.Coordinator.Checkpoint(token);
            int flushes = 0, atRoot = 0, atInstallation = 0, atPublication = 0, images = 0;
            database.Store.AfterTextIndexMutation = stage =>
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
                database.Store.AfterTextIndexMutation = null;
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
                (await GraphSchema.Open(image, reader).GetIndexesAsync()).ShouldBeEmpty();
                for (int pass = 0; pass < 8; pass++) { image.Coordinator.RunVersionPurgePass(token); }
                owner.ShouldBeGreaterThan(2UL);
                image.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
                GraphTextIndexTests.Registrations(image).ShouldNotContain(entry => entry.Id == owner);
            }
            await using var complete = await engine.OpenDatabaseAsync("committed", token);
            await using var committed = await complete.CreateSessionAsync(token);
            var rows = await RowsAsync(committed, "MATCH (n:N) SEARCH n IN (FULLTEXT INDEX ix FOR 'red') RETURN n.k");
            rows.Select(row => (long)row[0]!).Order().ShouldBe(Enumerable.Range(1, count).Select(key => (long)key));
            return flushes;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Full-text crash images converge on the committed generation and agree with a rebuild")]
    [InlineData(false)] [InlineData(true)]
    public async Task OpenAsync_CrashAtPublicationMaintenanceOrRetirement_ShouldRecover(bool edge)
    {
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = strategy;
        await using var engine = GraphDatabaseEngine.Create("images", options);
        var db = await engine.CreateDatabaseAsync("source");
        await using var writer = await db.CreateSessionAsync();
        string ddl = edge ? "CREATE FULLTEXT INDEX ix FOR ()-[n:R]-() ON EACH [n.p]" : "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
        string pattern = edge ? "MATCH ()-[n:R]->()" : "MATCH (n:N)";
        string search = pattern + " SEARCH n IN (FULLTEXT INDEX ix FOR 'red blue') SCORE AS s RETURN n.k,s";
        await writer.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 33)) +
            "] INSERT (:N {p:'red',k:k})-[:R {p:'red',k:k}]->(:Sink)");
        var baseline = GraphTextIndexTests.Registrations(db).Select(entry => entry.Id).ToArray();
        var images = new List<(string Name, string Stage, int State)>();
        int state = 0;
        string operation = "build";
        ulong owner = 0;
        bool committing = false;
        db.Store.IndexBuildStarted += id => owner = id;
        db.Store.BeforeIndexRegistrationInsert = () => Capture("root-allocation", state);
        db.Store.AfterTextIndexMutation = stage =>
        {
            Capture(stage, state);
            if (stage is "build-published" or "drop-tree") { committing = true; }
        };
        db.Store.AfterApply = () =>
        {
            if (operation is "update" or "delete" or "insert")
            {
                Capture(operation + "-applied", state);
                committing = true;
            }
        };
        try
        {
            await Commit("build", ddl);
            await Commit("update", pattern + " WHERE n.k=1 SET n.p='blue blue'");
            await Commit("delete", pattern + " WHERE n.k=2 " + (edge ? "DELETE n" : "DETACH DELETE n"));
            await Commit("insert", edge ? "MATCH (a:N {k:1}) INSERT (a)-[:R {p:'red',k:34}]->(a)" : "INSERT (:N {p:'red',k:34})");
            await Commit("drop", "DROP INDEX ix");
            for (int i = 0; i < 12; i++) { db.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        }
        finally
        {
            db.Store.BeforeIndexRegistrationInsert = null;
            db.Store.AfterApply = null;
            db.Store.AfterTextIndexMutation = null;
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null;
        }
        owner.ShouldBeGreaterThan(2UL);
        images.Count(image => image.Stage == "build-chunk").ShouldBeGreaterThanOrEqualTo(2);
        foreach (string stage in new[] { "owner", "catalog", "property", "root-allocation", "build-root", "build-installed",
            "publish-root", "publish-definition", "build-published",
            "posting-insert", "posting-delete", "drop-catalog", "drop-tree", "retire-registration", "reclaim-pages",
            "reclaim-batch", "reclaim-registration", "reclaimed" })
        { images.ShouldContain(item => item.Stage == stage, stage); }

        foreach (var image in images)
        {
            bool present = image.State is > 0 and < 5;
            for (int reopen = 0; reopen < 2; reopen++)
            {
                await using var recovered = await engine.OpenDatabaseAsync(image.Name);
                await using var reader = await recovered.CreateSessionAsync();
                var metadata = await GraphSchema.Open(recovered, reader).GetIndexesAsync();
                metadata.Count.ShouldBe(present ? 1 : 0, image.Stage);
                for (int i = 0; i < 8; i++) { recovered.Coordinator.RunVersionPurgePass(CancellationToken.None); }
                var registrations = GraphTextIndexTests.Registrations(recovered);
                registrations.Select(entry => entry.Id).Order().ShouldBe(baseline.Concat(present ? [owner] : Array.Empty<ulong>()).Order(), image.Stage);
                registrations.ShouldAllBe(entry => entry.Root > 0);
                if (!present)
                {
                    if (image.Stage != "root-allocation")
                    { recovered.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty(image.Stage); }
                    continue;
                }
                var actual = await RowsAsync(reader, search);
                var keys = Enumerable.Range(1, image.State >= 4 ? 34 : 33).Where(k => k != 2 || image.State < 3).Select(k => (long)k).ToArray();
                actual.Select(row => (long)row[0]!).Order().ToArray().ShouldBe(keys, image.Stage);
                var pin = await recovered.Coordinator.BeginSnapshotPinAsync();
                try
                {
                    var index = recovered.Store.FindPostings("ix", pin.Snapshot)!;
                    var counters = index.GetCounters(PostingTerm.EncodeKey("blue"));
                    counters.EntryCount.ShouldBe(keys.Length, image.Stage);
                    counters.TotalDocumentLength.ShouldBe(keys.Length + (image.State >= 2 ? 1 : 0), image.Stage);
                    counters.PostingCount.ShouldBe(image.State >= 2 ? 1 : 0, image.Stage);
                }
                finally { await recovered.Coordinator.RollbackAsync(pin); }
                if (reopen == 1)
                {
                    await reader.ExecuteAsync("DROP INDEX ix");
                    await reader.ExecuteAsync(ddl);
                    var rebuilt = await RowsAsync(reader, search);
                    actual.Select(row => (row[0], row[1])).ShouldBe(rebuilt.Select(row => (row[0], row[1])), image.Stage);
                }
            }
        }

        async Task Commit(string name, string statement)
        {
            operation = name;
            committing = false;
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
            {
                if (!committing) { return; }
                committing = false;
                Capture(name + "-commit-record", state + 1, false);
            };
            await writer.ExecuteAsync(statement);
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null;
            images.ShouldContain(item => item.Stage == name + "-commit-record");
            Capture(name + "-committed", ++state);
        }

        void Capture(string stage, int expected, bool flush = true)
        {
            if (flush)
            {
                db.DataStorage.WriteBackDirtyPages(int.MaxValue);
                db.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            }
            string name = "image" + images.Count;
            strategy.CopyDatabase("source", name);
            images.Add((name, stage, expected));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Failed or cancelled posting builds retire their committed registrations")]
    [InlineData(false)] [InlineData(true)]
    public async Task Execute_AbandonedBuild_ShouldReclaimAfterPurge(bool cancel)
    {
        await using var engine = GraphDatabaseEngine.Create("abandon", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 66)) + "] INSERT (:N {p:'red'})");
        using var interruption = new CancellationTokenSource();
        int chunks = 0;
        ulong owner = 0;
        db.Store.IndexBuildStarted += id => owner = id;
        db.Store.AfterTextIndexMutation = stage =>
        {
            if (cancel && stage == "build-chunk" && ++chunks == 2) { interruption.Cancel(); }
            if (!cancel && stage == "build-published") { throw new InvalidOperationException("Publication interrupted"); }
        };
        const string statement = "CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]";
        try
        {
            if (cancel)
            { await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(statement, cancellationToken: interruption.Token)); }
            else
            { await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement)); }
        }
        finally { db.Store.AfterTextIndexMutation = null; }
        (await GraphSchema.Open(db, session).GetIndexesAsync()).ShouldBeEmpty();
        for (int i = 0; i < 12; i++) { db.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        owner.ShouldBeGreaterThan(2UL);
        db.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
        GraphTextIndexTests.Registrations(db).ShouldNotContain(entry => entry.Id == owner);
        await session.ExecuteAsync(statement);
        (await RowsAsync(session, "MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'red') RETURN n.p")).Count.ShouldBe(66);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphVectorRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Vector and point crash images converge on the committed generation and agree with a rebuild")]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public async Task OpenAsync_CrashAtPublicationMaintenanceOrRetirement_ShouldRecover(bool edge, bool point)
    {
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = strategy;
        await using var engine = GraphDatabaseEngine.Create("images", options);
        var db = await engine.CreateDatabaseAsync("source");
        await using var writer = await db.CreateSessionAsync();
        string target = edge ? "()-[n:R]-()" : "(n:N)";
        string ddl = point ? $"CREATE POINT INDEX ix FOR {target} ON (n.p)"
            : $"CREATE VECTOR INDEX ix FOR {target} ON n.p OPTIONS {{dimension:2}}";
        string initial = point ? "point({x:1,y:0})" : "vector([1,0])";
        string moved = point ? "point({x:0,y:1})" : "vector([0,1])";
        string pattern = edge ? "MATCH ()-[n:R]->()" : "MATCH (n:N)";
        string search = point
            ? pattern + " WHERE point.distance(n.p,point({x:1,y:0}))<=2 RETURN n.k,n.p"
            : pattern + " SEARCH n IN (VECTOR INDEX ix FOR [1,0] LIMIT 66) SCORE AS s RETURN n.k,s";
        await writer.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 65)) +
            $"] INSERT (:N {{p:{initial},k:k}})-[:R {{p:{initial},k:k}}]->(:Sink)");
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
            await Commit("update", pattern + " WHERE n.k=1 SET n.p=" + moved);
            await Commit("delete", pattern + " WHERE n.k=2 " + (edge ? "DELETE n" : "DETACH DELETE n"));
            await Commit("insert", edge ? $"MATCH (a:N {{k:1}}) INSERT (a)-[:R {{p:{initial},k:66}}]->(a)" : $"INSERT (:N {{p:{initial},k:66}})");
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
        // A vector build inserts entry by entry. These points fit in one leaf, which the installation writes.
        images.Count(image => image.Stage == "build-chunk").ShouldBe(point ? 0 : 2);
        images.Count(image => image.Stage == "build-entry").ShouldBe(point ? 0 : 65);
        foreach (string stage in new[] { "owner", "catalog", "property", "root-allocation", "build-root",
            point ? "build-installed" : "build-entry", "publish-definition", "build-published",
            point ? "point-insert" : "vector-insert", point ? "point-delete" : "vector-delete", "drop-catalog", "drop-tree", "retire-registration", "reclaim-pages",
            "reclaim-batch", "reclaim-registration", "reclaimed" })
        { images.ShouldContain(item => item.Stage == stage, stage); }

        if (!point) { images.ShouldContain(item => item.Stage == "publish-root"); }
        foreach (var stage in new[] { "build", "insert", "update", "delete", "drop" })
        { images.ShouldContain(item => item.Stage == stage + "-committed"); }

        foreach (var image in images)
        {
            bool present = image.State is > 0 and < 5;
            for (int reopen = 0; reopen < 2; reopen++)
            {
                await using var recovered = await engine.OpenDatabaseAsync(image.Name);
                await using var reader = await recovered.CreateSessionAsync();
                var metadata = await GraphStatements.RowsAsync(reader, "SHOW INDEXES");
                metadata.Count.ShouldBe(present ? 1 : 0, image.Stage);
                for (int i = 0; i < 8; i++) { recovered.Coordinator.RunVersionPurgePass(CancellationToken.None); }
                var registrations = GraphTextIndexTests.Registrations(recovered);
                registrations.Select(entry => entry.Id).Order().ShouldBe(baseline.Concat(present ? [owner] : Array.Empty<ulong>()).Order(), image.Stage);
                registrations.ShouldAllBe(entry => entry.Root > 0);
                if (!present)
                {
                    if (image.Stage is not ("root-allocation" or "build-entry" or "publish-root" or "publish-definition"))
                    { recovered.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty(image.Stage); }
                    continue;
                }
                var actual = await RowsAsync(reader, search);
                var keys = Enumerable.Range(1, image.State >= 4 ? 66 : 65).Where(k => k != 2 || image.State < 3).Select(k => (long)k).ToArray();
                actual.Select(row => (long)row[0]!).Order().ToArray().ShouldBe(keys, image.Stage);
                var pin = await recovered.Coordinator.BeginSnapshotPinAsync();
                try
                {
                    if (point)
                    {
                        var tree = recovered.Store.FindPointIndex("ix", pin.Snapshot)!;
                        await using var cursor = tree.OpenCursor(pin.Snapshot, IndexKeyRange.All);
                        int count = 0;
                        while (await cursor.MoveNextAsync(CancellationToken.None))
                        {
                            var record = recovered.Store.PostingElement(cursor.CurrentEntryReference, pin.Snapshot).ShouldNotBeNull();
                            var fields = record.Node?.Properties ?? record.Relationship!.Value.Properties;
                            bool changed = image.State >= 2 && (long)fields["k"]! == 1;
                            fields["p"].ShouldBe(changed ? GraphPoint.Create(7203, 0, 1) : GraphPoint.Create(7203, 1, 0));
                            count++;
                        }
                        count.ShouldBe(keys.Length, image.Stage);
                        (await RowsAsync(reader, pattern + " WHERE n.p=point({x:0,y:1}) RETURN n.k"))
                            .Count.ShouldBe(image.State >= 2 ? 1 : 0);
                    }
                    else
                    {
                        // Check the graph directly too. An exact completion could otherwise mask lost entries.
                        var index = recovered.Store.FindVectorIndex("ix", pin.Snapshot)!;
                        var matches = index.Search(pin.Snapshot, DatabaseVector.Create([1, 0]), 100).ToArray();
                        matches.Length.ShouldBe(keys.Length, image.Stage);
                        foreach (var match in matches)
                        {
                            var record = recovered.Store.PostingElement(match.EntryReference, pin.Snapshot).ShouldNotBeNull();
                            var fields = record.Node?.Properties ?? record.Relationship!.Value.Properties;
                            double expected = image.State >= 2 && (long)fields["k"]! == 1 ? 1d : 0d;
                            match.Distance.ShouldBe(expected, image.Stage);
                            fields["p"].ShouldBe(expected == 1 ? DatabaseVector.Create([0, 1]) : DatabaseVector.Create([1, 0]));
                        }
                    }
                }
                finally { await recovered.Coordinator.RollbackAsync(pin); }
                if (reopen == 1 && image.Stage.EndsWith("-committed", StringComparison.Ordinal))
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

    [Theory(DisplayName = "Cohesion Test [Graph] - Failed or cancelled vector and point builds retire their committed registrations")]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public async Task Execute_AbandonedBuild_ShouldReclaimAfterPurge(bool cancel, bool point)
    {
        await using var engine = GraphDatabaseEngine.Create("abandon", GraphTextIndexTests.Quiet());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        string value = point ? "point({x:1,y:0})" : "vector([1,0])";
        await session.ExecuteAsync("FOR k IN [" + string.Join(',', Enumerable.Range(1, 66)) + $"] INSERT (:N {{p:{value}}})");
        using var interruption = new CancellationTokenSource();
        int chunks = 0;
        ulong owner = 0;
        db.Store.IndexBuildStarted += id => owner = id;
        db.Store.AfterTextIndexMutation = stage =>
        {
            if (cancel && (point ? stage == "build-installed" : stage == "build-chunk" && ++chunks == 2)) { interruption.Cancel(); }
            if (!cancel && stage == "build-published") { throw new InvalidOperationException("Publication interrupted"); }
        };
        string statement = point ? "CREATE POINT INDEX ix FOR (n:N) ON n.p" : "CREATE VECTOR INDEX ix FOR (n:N) ON n.p OPTIONS {dimension:2}";
        try
        {
            if (cancel)
            { await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(statement, cancellationToken: interruption.Token)); }
            else
            { await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement)); }
        }
        finally { db.Store.AfterTextIndexMutation = null; }
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldBeEmpty();
        for (int i = 0; i < 12; i++) { db.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        owner.ShouldBeGreaterThan(2UL);
        db.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
        GraphTextIndexTests.Registrations(db).ShouldNotContain(entry => entry.Id == owner);
        await session.ExecuteAsync(statement);
        (await RowsAsync(session, point ? "MATCH (n:N) WHERE n.p=point({x:1,y:0}) RETURN n.p" : "MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1,0] LIMIT 66) RETURN n.p")).Count.ShouldBe(66);
    }
}

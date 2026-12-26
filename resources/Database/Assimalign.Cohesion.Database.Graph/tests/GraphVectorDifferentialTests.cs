using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphVectorDifferentialTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Mixed node and relationship writes agree with independent vector scans through reopen")]
    public async Task Execute_MixedWrites_ShouldMatchVisibleElementsAndRanks()
    {
        var random = new Random(18731);
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("vectors", options);
        var database = await engine.CreateDatabaseAsync("graph");
        var session = await database.CreateSessionAsync();
        string[] values = ["vector([1,0])", "vector([2,3])", "vector([-2,1])", "vector([0,0])",
            "vector([3,2,1])", "'text'", "42", "vector([0,-1])"];
        string Value() => values[random.Next(values.Length)];
        string Insert(int key) => $"INSERT (:Base:N {{k:{key},p:{Value()},q:{Value()}}})-[:{(random.Next(2) == 0 ? "R" : "S")} {{k:{key},p:{Value()},q:{Value()}}}]->(:Sink)";
        for (int key = 0; key < 12; key++) { await session.ExecuteAsync(Insert(key)); }
        await session.ExecuteAsync("CREATE VECTOR INDEX nodes FOR (n:N) ON n.p OPTIONS {dimension:2}");
        await session.ExecuteAsync("CREATE VECTOR INDEX edges FOR ()-[r:R]-() ON r.p OPTIONS {dimension:2, similarity:'euclidean'}");
        for (int group = 0; group < 24; group++)
        {
            await session.ExecuteAsync("BEGIN");
            for (int i = 0; i < 64; i++)
            {
                if (i == 30) { await session.ExecuteAsync("SAVEPOINT saved"); }
                if (i == 40) { await session.ExecuteAsync("ROLLBACK TO saved"); }
                int key = random.Next(12);
                string node = $"MATCH (n:Base {{k:{key}}}) ";
                string edge = $"MATCH (n:Base {{k:{key}}})-[r]->(b:Sink) ";
                int action = random.Next(12);
                if (action < 2)
                {
                    await session.ExecuteAsync(edge + (action == 0 ? "DETACH DELETE n,b" : "DELETE r,n,b"));
                    await session.ExecuteAsync(Insert(key));
                    continue;
                }
                await session.ExecuteAsync(node + (action switch
                {
                    2 => "SET n:N", 3 => "REMOVE n:N", 4 => "SET n:M", 5 => "REMOVE n:M",
                    6 => "REMOVE n.p", 7 => "REMOVE n.q", 8 or 9 => "SET n.p=" + Value(), _ => "SET n.q=" + Value(),
                }));
                await session.ExecuteAsync(edge + (random.Next(6) switch
                {
                    0 => "REMOVE r.p", 1 => "REMOVE r.q", 2 or 3 => "SET r.p=" + Value(), _ => "SET r.q=" + Value(),
                }));
            }
            await session.ExecuteAsync(group % 5 == 3 ? "ROLLBACK" : "COMMIT");
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("INSERT (:N {p:vector([1,0])})-[:R {p:vector([1,0]),bad:$half,worse:$half}]->(:Sink)",
                    new Dictionary<string, object?> { ["half"] = GraphStatements.HalfElement }));
            failure.Diagnostics.ShouldContain(item => item.Code == "CG02009");
            await CompareAsync(database, session);
        }
        await session.DisposeAsync();
        await database.DisposeAsync();
        await using var reopened = await engine.OpenDatabaseAsync("graph");
        await using var reader = await reopened.CreateSessionAsync();
        await CompareAsync(reopened, reader);
    }

    private static async Task CompareAsync(GraphDatabase database, GraphDatabaseSession session)
    {
        var pin = await database.Coordinator.BeginSnapshotPinAsync();
        try
        {
            var nodes = database.Store.GetNodes(null, pin.Snapshot);
            var allEdges = new List<StoredGraphRelationship>();
            foreach (var sink in nodes.Where(node => node.Labels.Contains("Sink")))
            { allEdges.AddRange(await database.Store.GetIncidentAsync(sink.Id, pin.Snapshot)); }
            allEdges.Count.ShouldBe(12);
            await Compare("MATCH (n) SEARCH n IN (VECTOR INDEX nodes FOR [1,0] LIMIT 20) SCORE AS s RETURN n.k,s,vector.similarity.cosine(n.p,vector([1,0]))",
                nodes.Where(n => n.Labels.Contains("N")).Select(n => (n.Id, n.Properties)), true);
            await Compare("MATCH ()-[r]->() SEARCH r IN (VECTOR INDEX edges FOR [1,0] LIMIT 20) SCORE AS s RETURN r.k,s,vector.similarity.euclidean(r.p,vector([1,0]))",
                allEdges.Where(r => r.Type == "R").Select(r => (r.Id, r.Properties)), false);

            async Task Compare(string gql, IEnumerable<(ulong Id, IReadOnlyDictionary<string, object?> Properties)> source, bool cosine)
            {
                var expected = source.Where(item => item.Properties.TryGetValue("p", out var p) &&
                    p is DatabaseVector { Dimension: 2 } v && (!cosine || v.Components[0] != 0 || v.Components[1] != 0))
                    .Select(item => (item.Id, Key: (long)item.Properties["k"]!)).ToArray();
                var rows = await RowsAsync(session, gql);
                rows.Select(row => (long)row[0]!).Order().ShouldBe(expected.Select(item => item.Key).Order());
                foreach (var row in rows) { ((double)row[1]!).ShouldBe((double)row[2]!, 1e-14); }
                var index = database.Store.FindVectorIndex(cosine ? "nodes" : "edges", pin.Snapshot)!;
                var matches = index.Search(pin.Snapshot, DatabaseVector.Create([1, 0]), 20, 4096).ToArray();
                matches.Select(m => database.Store.PostingElement(m.EntryReference, pin.Snapshot)!.Value.Id)
                    .Order().ShouldBe(expected.Select(item => item.Id).Order());
            }
        }
        finally { await database.Coordinator.RollbackAsync(pin); }
    }
}

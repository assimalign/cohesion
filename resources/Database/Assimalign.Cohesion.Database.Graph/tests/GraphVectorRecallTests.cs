using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Graph.Tests.GraphTypedValueTests;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphVectorRecallTests
{
    private readonly ITestOutputHelper _output;

    public GraphVectorRecallTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Graph] - Clustered recall at ten across vector edits, rollback, filters and reopen")]
    public async Task Execute_ClusteredVectors_ShouldRecoverExactNeighbors()
    {
        const int count = 5000, dimension = 64, queries = 32;
        var random = new Random(7843);
        var centers = Enumerable.Range(0, 8).Select(_ => Enumerable.Range(0, dimension)
            .Select(_ => random.NextSingle() * 2 - 1).ToArray()).ToArray();
        DatabaseVector Sample() => DatabaseVector.Create(centers[random.Next(centers.Length)]
            .Select(x => x + random.NextSingle() - 0.5f).ToArray());
        var live = Enumerable.Range(0, count).ToDictionary(i => i, _ => Sample());
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("recall", options);
        var db = await engine.CreateDatabaseAsync("graph");
        await using (var writer = await db.CreateSessionAsync())
        {
            async Task Insert(int start, int length)
            {
                var rows = Enumerable.Range(start, length).Select(i => new Dictionary<string, object?>
                { ["k"] = (long)i, ["v"] = live[i], ["bucket"] = (long)(i % 100) }).ToArray();
                await writer.ExecuteAsync("FOR row IN $rows INSERT (:N {k:row.k,v:row.v,bucket:row.bucket})",
                    new Dictionary<string, object?> { ["rows"] = rows });
            }
            for (int i = 0; i < count; i += 100) { await Insert(i, 100); }
            foreach (string name in new[] { "cosine", "euclidean" })
            {
                await writer.ExecuteAsync($"CREATE VECTOR INDEX {name} FOR (n:N) ON n.v OPTIONS {{dimension:64,similarity:'{name}'}}");
            }
            for (int group = 0; group < 10; group++)
            {
                int start = group * 20;
                var replacements = Enumerable.Range(start, 20).Select(_ => Sample()).ToArray();
                for (int i = 0; i < 20; i++) { live[count + start + i] = Sample(); }
                await writer.ExecuteAsync("BEGIN");
                await writer.ExecuteAsync($"MATCH (n:N) WHERE n.k>={start} AND n.k<{start + 20} DELETE n");
                await writer.ExecuteAsync($"MATCH (n:N) WHERE n.k>={start + 200} AND n.k<{start + 220} SET n.v=$vectors[n.k-{start + 200}]",
                    new Dictionary<string, object?> { ["vectors"] = replacements });
                await Insert(count + start, 20);
                bool rollback = group % 5 == 2;
                await writer.ExecuteAsync(rollback ? "ROLLBACK" : "COMMIT");
                for (int i = 0; i < 20; i++)
                {
                    live.Remove((rollback ? count : 0) + start + i);
                    if (!rollback) { live[start + 200 + i] = replacements[i]; }
                }
            }
        }
        await db.DisposeAsync();
        await using var reopened = await engine.OpenDatabaseAsync("graph");
        await using var session = await reopened.CreateSessionAsync();
        var population = await RowsAsync(session, "MATCH (n:N) RETURN n.k,n.v");
        population.Count.ShouldBe(count);
        foreach (var row in population) { row[1].ShouldBe(live[(int)(long)row[0]!]); }
        var probes = Enumerable.Range(0, queries).Select(_ => Sample()).ToArray();
        foreach (var (name, metric) in new[] { ("cosine", VectorMetric.Cosine), ("euclidean", VectorMetric.L2) })
        {
            foreach (int keep in new[] { 100, 50, 10, 1 })
            {
                int found = 0;
                string where = keep == 100 ? "" : " WHERE n.bucket < $keep";
                string query = $"MATCH (n) SEARCH n IN (VECTOR INDEX {name} FOR $q{where} LIMIT 10) SCORE AS s " +
                    $"RETURN n.k,n.v,n.bucket,s,vector.similarity.{name}(n.v,$q),n IS LABELED N";
                foreach (var probe in probes)
                {
                    var exact = live.Where(pair => pair.Key % 100 < keep)
                        .OrderBy(pair => VectorDistance.Measure(metric, probe, pair.Value)).ThenBy(pair => pair.Key)
                        .Take(10).Select(pair => pair.Key).ToHashSet();
                    var rows = await RowsAsync(session, query, new Dictionary<string, object?> { ["q"] = probe, ["keep"] = keep });
                    rows.Select(row => row[0]).Distinct().Count().ShouldBe(10);
                    rows.Count.ShouldBe(10);
                    double previous = double.PositiveInfinity;
                    foreach (var row in rows)
                    {
                        int key = (int)(long)row[0]!;
                        row[1].ShouldBe(live[key]);
                        row[1].ShouldBeOfType<DatabaseVector>().Dimension.ShouldBe(dimension);
                        ((long)row[2]!).ShouldBeLessThan((long)keep);
                        double score = (double)row[3]!;
                        score.ShouldBe((double)row[4]!, 1e-14);
                        score.ShouldBeLessThanOrEqualTo(previous);
                        previous = score;
                        row[5].ShouldBe(true);
                        if (exact.Contains(key)) { found++; }
                    }
                }
                double recall = (double)found / (10 * queries);
                _output.WriteLine($"{name} keep={keep}% hits={found}/{queries * 10} recall={recall:F6}");
                if (keep == 100) { recall.ShouldBeGreaterThanOrEqualTo(0.95); }
            }
        }
    }
}

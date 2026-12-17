using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphTypedStreamTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - 3000 mixed typed writes agree with the model after each transaction and reopen")]
    public async Task Execute_MixedWrites_ShouldMatchModelIncludingRollback()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var options = GraphTextIndexTests.Quiet();
        options.RootPath = root;
        var random = new Random(1810);
        var expected = new Dictionary<(bool Edge, int Key), Values>();
        int[] dimensions = [1, 2, 16, 1536, 2000, 2017, 3072, 16000];
        int[] srids = [0, 4326, 4979, 7203, 9157];
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("stream", options))
            {
                var database = await engine.CreateDatabaseAsync("graph");
                await using var session = await database.CreateSessionAsync();
                await session.ExecuteAsync("INSERT (:Source), (:Target)");
                for (int group = 0; group < 100; group++)
                {
                    var prior = new Dictionary<(bool, int), Values>(expected);
                    await session.ExecuteAsync("BEGIN");
                    for (int i = 0; i < 30; i++)
                    {
                        bool edge = random.Next(2) == 0;
                        int key = random.Next(10);
                        int srid = srids[random.Next(srids.Length)];
                        var point = GraphPoint.Create(srid, random.Next(-180,181), random.Next(-90,91),
                            srid is 4979 or 9157 ? random.NextDouble() : null);
                        var vector = GraphTypedValueTests.Vector(dimensions[random.Next(dimensions.Length)], random.Next(-10000,10000));
                        var parameters = new Dictionary<string, object?> { ["k"] = (long)key, ["v"] = vector, ["p"] = point };
                        string match = edge ? "MATCH ()-[e:R {k:$k}]->() " : "MATCH (e:N {k:$k}) ";
                        string text;
                        if (!expected.TryGetValue((edge,key), out var values))
                        {
                            text = edge ? "MATCH (a:Source),(b:Target) INSERT (a)-[:R {k:$k,v:$v,p:$p}]->(b)"
                                : "INSERT (:N {k:$k,v:$v,p:$p})";
                            expected.Add((edge,key), new(vector, point));
                        }
                        else if (random.Next(4) == 0)
                        {
                            text = match + "DELETE e";
                            expected.Remove((edge,key));
                        }
                        else if (values.Vector is not null && random.Next(4) == 0)
                        {
                            text = match + "REMOVE e.v";
                            expected[(edge,key)] = values with { Vector = null };
                        }
                        else if (values.Point is not null && random.Next(4) == 0)
                        {
                            text = match + "REMOVE e.p";
                            expected[(edge,key)] = values with { Point = null };
                        }
                        else
                        {
                            text = match + "SET e.v=$v,e.p=$p";
                            expected[(edge,key)] = new(vector, point);
                        }
                        (await session.ExecuteAsync(text, parameters)).AffectedCount.ShouldBe(1, $"group {group} operation {i}");
                    }
                    bool rollback = random.Next(4) == 0;
                    await session.ExecuteAsync(rollback ? "ROLLBACK" : "COMMIT");
                    if (rollback) { expected = prior; }
                    database.Coordinator.RunVersionPurgePass(default);
                    await CompareAsync(session);
                }
            }

            await using var reopened = GraphDatabaseEngine.Create("reopen", new() { RootPath = root });
            var recovered = await reopened.OpenDatabaseAsync("graph");
            await using var reader = await recovered.CreateSessionAsync();
            await CompareAsync(reader);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

        async Task CompareAsync(GraphDatabaseSession session)
        {
            foreach (bool edge in new[] { false, true })
            {
                string match = edge ? "MATCH (:Source)-[e:R]->(:Target)" : "MATCH (e:N)";
                var actual = await GraphTypedValueTests.RowsAsync(session, match + " RETURN e.k,e.v,e.p ORDER BY e.k");
                var model = expected.Where(pair => pair.Key.Edge == edge).OrderBy(pair => pair.Key.Key).ToArray();
                actual.Count.ShouldBe(model.Length);
                for (int i = 0; i < model.Length; i++)
                {
                    actual[i][0].ShouldBe((long)model[i].Key.Key);
                    actual[i][1].ShouldBe(model[i].Value.Vector);
                    actual[i][2].ShouldBe(model[i].Value.Point);
                }
            }
        }
    }

    private sealed record Values(DatabaseVector? Vector, GraphPoint? Point);
}

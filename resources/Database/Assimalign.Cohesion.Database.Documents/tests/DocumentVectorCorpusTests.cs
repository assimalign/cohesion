using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentVectorCorpusTests
{
    private readonly ITestOutputHelper _output;

    public DocumentVectorCorpusTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Documents] - Brute force checks four graph metrics, selective pages, churn, reopen and exact fallback")]
    public async Task Execute_ClusteredVectors_ShouldFillEveryPageAndMatchExactDistances()
    {
        string[] metrics = ["L2", "L2_SQUARED", "COSINE", "DOT"];
        int[] filters = [100, 50, 10, 1];
        var random = new Random(1638);
        var centers = Enumerable.Range(0, 12).Select(_ => Enumerable.Range(0, 64)
            .Select(_ => random.Next(-5000, 5001)).ToArray()).ToArray();
        string Point(int cluster) => DocumentVectorOracle.Array(centers[cluster].Select(coordinate =>
            (coordinate + random.Next(-2000, 2001)) / 10000m).ToArray());
        string Json(int id) => "{\"bucket\":" + id % 100 + ",\"v\":" + Point(random.Next(centers.Length)) + "}";
        var oracle = new DocumentVectorOracle();
        var hits = new int[4, 4];
        var trials = new int[4, 4];
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = DocumentDatabaseEngine.Create("vectors", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        for (int i = 0; i < 5000; i++)
        {
            string id = i.ToString("D5"), json = Json(i);
            await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json));
            oracle.Put(id, json);
        }
        string[] invalid = ["{\"bucket\":0}", "{\"bucket\":0,\"v\":[1]}", "{\"bucket\":0,\"v\":null}",
            "{\"bucket\":0,\"v\":[\"bad\"," + string.Join(',', Enumerable.Repeat(0, 63)) + "]}"];
        for (int i = 0; i < invalid.Length; i++)
        {
            await items.PutAsync(session, "bad" + i, Encoding.UTF8.GetBytes(invalid[i]));
            oracle.Put("bad" + i, invalid[i]);
        }
        for (int m = 0; m < metrics.Length; m++)
        {
            await session.ExecuteAsync($"CREATE VECTOR INDEX ix{m} ON items (v VECTOR) WITH {{\"dimension\":64,\"similarity\":\"{metrics[m]}\"}}");
        }
        _output.WriteLine("Built four indexes");
        await SampleAsync(session);
        var active = Enumerable.Range(0, 5000).ToList();
        int serial = active.Count;
        for (int group = 0; group < 30; group++)
        {
            var next = new List<int>(active);
            var changes = new List<(string Id, string? Json)>();
            await using var transaction = await session.BeginTransactionAsync();
            for (int i = 0; i < 100; i++)
            {
                int at = random.Next(next.Count);
                int number = next[at];
                if (i % 4 == 1) { number = serial++; next.Add(number); }
                string id = number.ToString("D5");
                string? json = null;
                if (i % 4 == 0)
                {
                    (await items.DeleteAsync(session, id)).ShouldBeTrue();
                    next.RemoveAt(at);
                }
                else
                {
                    json = Json(number);
                    await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json));
                }
                changes.Add((id, json));
            }
            if (group % 5 == 0) { await transaction.RollbackAsync(); }
            else
            {
                await transaction.CommitAsync();
                active = next;
                foreach (var (id, value) in changes) { oracle.Put(id, value); }
            }
            await CheckAsync(session, group % 4, group / 4 % 4, Point(group % centers.Length), 0, false);
        }

        await session.DisposeAsync();
        await database.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync("library");
        await using var reader = await reopened.CreateSessionAsync();
        await SampleAsync(reader);
        for (int m = 0; m < metrics.Length; m++)
        {
            for (int f = 0; f < filters.Length; f++)
            {
                double recall = (double)hits[m, f] / trials[m, f];
                _output.WriteLine($"recall@10 {metrics[m]} {filters[f]}% {hits[m, f]}/{trials[m, f]} = {recall:F5}");
                if (f == 0) { recall.ShouldBeGreaterThanOrEqualTo(0.95); }
            }
            string target = Point(m);
            for (int f = 0; f < filters.Length; f++) { await CheckAsync(reader, m, f, target, 2, false, nullsFirst: true); }
            await reader.ExecuteAsync($"DROP VECTOR INDEX ix{m} ON items");
            for (int f = 0; f < filters.Length; f++) { await CheckAsync(reader, m, f, target, 2, true, nullsFirst: true); }
        }

        async Task SampleAsync(DocumentDatabaseSession source)
        {
            for (int sample = 0; sample < 8; sample++)
            {
                string point = Point(sample);
                for (int m = 0; m < metrics.Length; m++)
                {
                    for (int f = 0; f < filters.Length; f++)
                    {
                        await CheckAsync(source, m, f, point, 0, false);
                        if (sample == 0) { await CheckAsync(source, m, f, point, 5, false); }
                    }
                }
            }
        }

        async Task CheckAsync(DocumentDatabaseSession source, int m, int f, string point, int offset, bool exact, bool nullsFirst = false)
        {
            using var query = JsonDocument.Parse(point);
            var parameters = new Dictionary<string, object?> { ["q"] = query.RootElement };
            string distance = $"APPROX_VECTOR_DISTANCE(d.v,@q,\"{metrics[m]}\")";
            string predicate = f == 0 ? "" : $" WHERE d.bucket < {filters[f]}";
            string placement = nullsFirst ? "" : " NULLS LAST";
            string statement = $"SELECT META(d).id AS id, {distance} AS dist FROM items d{predicate} ORDER BY {distance}{placement} LIMIT 10 OFFSET {offset}";
            var ranked = oracle.Rank(query.RootElement, metrics[m], filters[f]);
            var byId = ranked.ToDictionary(r => r.Id, r => r.Distance);
            var page = (nullsFirst ? ranked.AsEnumerable() : ranked.Where(r => r.Distance.HasValue)).Skip(offset).Take(10).ToArray();
            var actual = new List<(string Id, decimal? Distance)>();
            await using var result = (DatabaseResultSet)await source.ExecuteAsync(statement, parameters, CancellationToken.None);
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { actual.Add((row.GetString(0)!, (decimal?)row.GetValue(1))); }
            actual.Count.ShouldBe(10, statement);
            actual.Select(r => r.Id).Distinct().Count().ShouldBe(10);
            actual.Select(r => r.Distance).ShouldBe(actual.Select(r => r.Distance).Order());
            for (int i = 0; i < actual.Count; i++)
            {
                byId[actual[i].Id].ShouldBe(actual[i].Distance, statement);
                if (exact || page[i].Distance is null || actual[i].Distance is null) { actual[i].ShouldBe(page[i], statement); }
            }
            if (!exact)
            {
                source.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0, statement);
                if (offset == 0)
                {
                    hits[m, f] += actual.Intersect(page).Count();
                    trials[m, f] += page.Length;
                }
            }
            else { source.LastQueryIndexEntriesRead.ShouldBe(0); }
        }
    }
}

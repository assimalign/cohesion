using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentPlanarOracle;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentPlanarCorpusTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Planar cells and exact pages agree with brute force through churn and reopen")]
    public async Task Execute_ClusteredPoints_ShouldEqualBruteForce()
    {
        var oracle = new DocumentPlanarOracle();
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = DocumentDatabaseEngine.Create("planar", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("places");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        using var origin = JsonDocument.Parse("[0,0]");
        var parameters = new Dictionary<string, object?> { ["q"] = origin.RootElement };
        for (int i = 0; i < 5000; i++)
        {
            string id = i.ToString("D5", CultureInfo.InvariantCulture);
            await items.PutAsync(session, id, Encoding.UTF8.GetBytes(oracle.Put(id, i)));
        }
        await session.ExecuteAsync(Custom);
        await SampleAsync(session);
        for (int batch = 0; batch < 30; batch++)
        {
            var next = oracle.Copy();
            await using var transaction = await session.BeginTransactionAsync();
            for (int i = 0; i < 100; i++)
            {
                int number = 100 * batch + i;
                string id = (i % 4 == 1 ? 5000 + number : number).ToString("D5", CultureInfo.InvariantCulture);
                if (i % 4 == 0)
                {
                    (await items.DeleteAsync(session, id)).ShouldBeTrue();
                    next.Delete(id);
                }
                else
                {
                    await items.PutAsync(session, id, Encoding.UTF8.GetBytes(next.Put(id, 9011 + number)));
                }
            }
            await CheckAsync(session, next, Circle, 4, true, true, batch, 31);
            if (batch % 5 == 0) { await transaction.RollbackAsync(); }
            else { await transaction.CommitAsync(); oracle = next; }
            await CheckAsync(session, oracle, batch % 2 == 0 ? Box : Polygon, 6, false, false, 0, 5000);
            await CheckAsync(session, oracle, null, 2, true, batch % 2 == 0, 21, 37);
        }

        await session.DisposeAsync();
        await database.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync("places");
        await using var reader = await reopened.CreateSessionAsync();
        await SampleAsync(reader);
        await reader.ExecuteAsync("DROP INDEX points ON items");
        await reader.ExecuteAsync(Create);
        await SampleAsync(reader);
        await reader.ExecuteAsync("DROP INDEX points ON items");
        await SampleAsync(reader, indexed: false);

        async Task SampleAsync(DocumentDatabaseSession source, bool indexed = true)
        {
            foreach (string predicate in new[] { Box, Circle, Polygon })
            {
                await CheckAsync(source, oracle, predicate, 19, false, false, 0, 5000, indexed);
                await CheckAsync(source, oracle, predicate, 3, true, false, 7, 45, indexed);
            }
            await CheckAsync(source, oracle, null, 19, true, false, 217, 120, indexed);
            await CheckAsync(source, oracle, null, 19, true, true, 21, 78, indexed);
            await CheckAsync(source, oracle, null, 1, true, true, 249, 100, indexed);
        }

        async Task CheckAsync(DocumentDatabaseSession source, DocumentPlanarOracle model, string? predicate,
            int buckets, bool ordered, bool last, int offset, int count, bool indexed = true)
        {
            string sql = Nearest + " WHERE d.bucket < " + buckets + (predicate is null ? "" : " AND " + predicate) +
                (ordered ? Order + (last ? " NULLS LAST" : "") : "") + $" LIMIT {count} OFFSET {offset}";
            var expected = model.Page(predicate, buckets, ordered, last, offset, count);
            var actual = new List<(string Id, decimal? Distance)>();
            await using var result = (DatabaseResultSet)await source.ExecuteAsync(sql, parameters, CancellationToken.None);
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { actual.Add((row.GetString(0)!, (decimal?)row.GetValue(1))); }
            actual.Count.ShouldBe(expected.Length, sql);
            for (int i = 0; i < expected.Length; i++) { actual[i].ShouldBe(expected[i], sql); }
            (source.LastQueryIndexEntriesRead > 0).ShouldBe(indexed, sql);
        }
    }
}

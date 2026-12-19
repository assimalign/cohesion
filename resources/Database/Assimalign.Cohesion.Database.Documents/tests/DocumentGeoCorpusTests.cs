using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentGeoOracle;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentGeoCorpusTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Mixed geographies and nearest pages match a spherical scan before and after reopen")]
    public async Task Execute_MixedShapes_ShouldMatchOracle()
    {
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = DocumentDatabaseEngine.Create("geo", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("places");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        foreach (var (id, content) in InputRows()) { await items.PutAsync(session, id, content); }
        await CheckAsync(session, false, false);

        await session.ExecuteAsync(Create);
        await CheckAsync(session, true, true);
        await session.DisposeAsync();
        await database.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync("places");
        await using var reader = await reopened.CreateSessionAsync();
        await CheckAsync(reader, true, false);
        await reader.ExecuteAsync(Drop);
        await CheckAsync(reader, false, true);
    }

    private static async Task CheckAsync(DocumentDatabaseSession source, bool indexed, bool full)
    {
        foreach (string query in Queries(full))
        {
            using var json = JsonDocument.Parse(query);
            var parameters = Parameters(json.RootElement);
            var points = new Dictionary<string, double>();
            foreach (var (sql, expected) in Cases(query, points))
            {
                var actual = new List<(string, decimal?, bool?, bool?, bool?)>();
                await using var result = (DatabaseResultSet)await source.ExecuteAsync(sql, parameters, CancellationToken.None);
                await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                {
                    actual.Add((row.GetString(0)!, (decimal?)row.GetValue(1),
                        sql == Project ? (bool?)row.GetValue(2) : null,
                        sql == Project ? (bool?)row.GetValue(3) : null,
                        sql == Project ? (bool?)row.GetValue(4) : null));
                }

                if (sql == Project)
                {
                    actual.ToArray().ShouldBe(expected, query);
                    foreach (var row in actual) { CheckPoint(points, row.Item1, row.Item2, row.Item5); }
                }
                else
                {
                    actual.Select(row => (row.Item1, row.Item2)).ShouldBe(
                        expected.Select(row => (row.Id, row.Distance)), sql + " " + query);
                }
                if (!indexed) { source.LastQueryIndexEntriesRead.ShouldBe(0); }
                if (indexed && query == Origin && (sql.Contains(" WHERE GEO_") || sql.Contains(" ORDER BY ")))
                { source.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0, sql); }
            }
        }
    }
}

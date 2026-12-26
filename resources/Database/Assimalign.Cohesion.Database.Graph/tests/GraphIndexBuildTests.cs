using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphIndexBuildTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Index build: an index should hold the same entries whether it is built or maintained")]
    [InlineData("TEXT", 1)]
    [InlineData("TEXT", 2)]
    [InlineData("", 3)]
    [InlineData("", 4)]
    [InlineData("POINT", 5)]
    public async Task CreateIndex_ExistingNodes_ShouldEqualMaintainedIndex(string kind, int seed)
    {
        // Arrange: the same statements run before the index exists and after it.
        await using var engine = GraphDatabaseEngine.Create("index-build", GraphTextIndexTests.Quiet());
        var built = await engine.CreateDatabaseAsync("built", CancellationToken.None);
        var maintained = await engine.CreateDatabaseAsync("maintained", CancellationToken.None);
        await using var builder = await built.CreateSessionAsync(CancellationToken.None);
        await using var maintainer = await maintained.CreateSessionAsync(CancellationToken.None);
        string create = $"CREATE {kind} INDEX ix FOR (n:N) ON (n.p)";
        await maintainer.ExecuteAsync(create, cancellationToken: CancellationToken.None);
        foreach (var session in new[] { builder, maintainer }) { await WriteAsync(session, kind, new Random(seed)); }

        // Act
        await builder.ExecuteAsync(create, cancellationToken: CancellationToken.None);

        // Assert: keys by the application's own key, because the two databases number their nodes differently.
        var expected = await ReadEntriesAsync(maintained);
        expected.Count.ShouldBeGreaterThan(500);
        (await ReadEntriesAsync(built)).ShouldBe(expected);

        // Act: the built index takes later writes as the maintained one does.
        foreach (var session in new[] { builder, maintainer })
        {
            await session.ExecuteAsync("MATCH (n:N) WHERE n.k>=100 AND n.k<200 DELETE n", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("MATCH (n:N {k:300}),(m:N {k:301}) SET m.p=n.p", cancellationToken: CancellationToken.None);
            await WriteAsync(session, kind, new Random(seed + 100), first: 10_000, count: 200);
        }

        // Assert
        (await ReadEntriesAsync(built)).ShouldBe(await ReadEntriesAsync(maintained));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Index build: the default work limit should allow a text index over a million characters")]
    public async Task CreateTextIndex_MillionCharacters_ShouldFitDefaultWork()
    {
        // Arrange
        const int count = 2_600;
        await using var engine = GraphDatabaseEngine.Create("index-build", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphTextIndexReviewTests.PopulateAsync(session, count, GraphTextIndexTests.UniqueAscii(400), appendKey: true);

        // Act
        await session.ExecuteAsync("CREATE TEXT INDEX ix FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Assert: one unit for each node and one for each text.
        session.LastStatementMetrics!.Physical.ShouldBe(2 * count);
        (await GraphTextIndexTests.RowsAsync(session, GraphTextIndexTests.Query("ENDS WITH"), "2599")).ShouldHaveSingleItem()[0].ShouldBe(2_599L);
        (await GraphTextIndexTests.RowsAsync(session, GraphTextIndexTests.Query("CONTAINS"), "aab")).Count.ShouldBe(count);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Index build: a text index should be refused before it writes a page when its entries need too much memory")]
    public async Task CreateTextIndex_MemoryLimit_ShouldRefuseBeforeFirstPage()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("index-build", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphTextIndexReviewTests.PopulateAsync(session, 2_000, GraphTextIndexTests.UniqueAscii(1_000));
        int owners = database.DataStorage.GetIndexOwners(0).Count;
        int started = 0;
        database.Store.IndexBuildStarted += _ => started++;
        var request = GraphQueryRequest.FromGql("CREATE TEXT INDEX ix FOR (n:N) ON (n.p)", null, new GraphQueryLimits { MemoryBytes = 4 * 1024 * 1024 });

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(request, CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05020");
        started.ShouldBe(0);
        database.DataStorage.GetIndexOwners(0).Count.ShouldBe(owners);
        session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Index build: the smallest index should charge the pages that a build fills in memory")]
    [InlineData("", "'abc'")]
    [InlineData("TEXT", "'abc'")]
    [InlineData("POINT", "point({x:1,y:2})")]
    public async Task CreateIndex_OneNode_ShouldChargeBuildPages(string kind, string value)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("index-build", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync($"INSERT (:N {{p:{value}}})", cancellationToken: CancellationToken.None);

        // Act
        await session.ExecuteAsync($"CREATE {kind} INDEX ix FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);

        // Assert: eight full leaves, the leaf the build fills and one node for each level.
        session.LastStatementMetrics!.Memory.PeakRetainedBytes.ShouldBeInRange(12 * 8 * 1024, 128 * 1024);
    }

    private static async Task WriteAsync(GraphDatabaseSession session, string kind, Random random, int first = 0, int count = 700)
    {
        for (int start = first; start < first + count; start += 50)
        {
            var values = Enumerable.Range(0, 50).Select(_ => Value(kind, random)).ToArray();
            string rows = kind == "POINT"
                ? string.Join(',', values.Select((value, i) => $"(:N {{k:{start + i},p:{value}}})"))
                : string.Join(',', values.Select((_, i) => $"(:N {{k:{start + i},p:$v{i}}})"));
            var parameters = kind == "POINT" ? null : values.Select((value, i) => (Name: "v" + i, value)).ToDictionary(pair => pair.Name, pair => pair.value);
            await session.ExecuteAsync("INSERT " + rows, parameters, CancellationToken.None);
        }
    }

    private static object? Value(string kind, Random random) => kind switch
    {
        "POINT" => $"point({{x:{random.Next(-50, 50)},y:{random.Next(-50, 50)}}})",
        "TEXT" => random.Next(8) switch
        {
            0 => (object)(long)random.Next(100),
            1 => "ab",
            _ => string.Concat(Enumerable.Range(0, random.Next(3, 40)).Select(_ => (char)random.Next('a', 'f'))),
        },
        _ => random.Next(6) switch
        {
            0 => (object)(long)random.Next(-100, 100),
            1 => random.NextDouble() * 200 - 100,
            2 => random.Next(2) == 0,
            3 => new string((char)random.Next('a', 'z'), random.Next(300)),
            _ => string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => (char)random.Next('a', 'z'))),
        },
    };

    // An entry's key ends in the node id, which the caller's own key replaces.
    private static async Task<List<string>> ReadEntriesAsync(GraphDatabase database)
    {
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        try
        {
            // The trees that every graph has carry ids above the range of allocated ones.
            ulong id = GraphTextIndexTests.Registrations(database).Single(registration => registration.Id <= long.MaxValue).Id;
            var manager = BTreeIndexManager.Create(new()
            {
                Storage = database.DataStorage,
                TransactionSource = _ => throw new InvalidOperationException("Read-only measurement"),
                ExistingIndexes = [new(id, new IndexDefinition("graph"), GraphTextIndexTests.ReadIndexRoot(database, id))],
            });
            manager.TryGetIndex(id, "graph", out var index).ShouldBeTrue();
            var entries = new List<string>();
            await using var cursor = index.OpenCursor(context.Snapshot, IndexKeyRange.All);
            while (await cursor.MoveNextAsync(CancellationToken.None))
            {
                var node = database.Store.PostingElement(cursor.CurrentEntryReference, context.Snapshot).ShouldNotBeNull().Node!.Value;
                entries.Add(Convert.ToHexString(cursor.CurrentKey.Encoded.Span[..^8]) + ":" + node.Properties["k"]);
            }
            return entries;
        }
        finally { await database.Coordinator.RollbackAsync(context, CancellationToken.None); }
    }
}

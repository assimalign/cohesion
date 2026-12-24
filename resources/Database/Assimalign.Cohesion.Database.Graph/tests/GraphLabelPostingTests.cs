using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Checks posting work independently of the number of nodes a label scan returns.
/// </summary>
public sealed class GraphLabelPostingTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Each label union head needs a grant and exhaustion costs nothing (#1746)")]
    public async Task Execute_Union_ShouldAdmitEachHeadBeforeReadingAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("label-budget", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var labels = Enumerable.Range(0, 12).Select(i => $"L{i}").ToArray();
        await GraphStatements.RunAsync(session, "INSERT " + string.Join(',', labels.Select(label => $"(:{label})")));
        string source = $"MATCH (n:{string.Join('|', labels)}) RETURN 1";
        var limited = GraphQueryRequest.FromGql(source, null, new GraphQueryLimits { WorkUnits = 1 });
        var exact = GraphQueryRequest.FromGql(source, null, new GraphQueryLimits { WorkUnits = 12 });
        int reads = 0;
        long before = database.Store.LabelEntriesVisited;
        database.Store.OnLabelEntryRead = () => reads++;

        // Act
        try
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync(limited, CancellationToken.None));

            // Assert
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05004");
            reads.ShouldBe(1);
            AssertWork(session, before, 1);

            // Act
            reads = 0;
            before = database.Store.LabelEntriesVisited;
            int rows = 0;
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync(exact, CancellationToken.None))
            {
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows++; }
            }

            // Assert
            rows.ShouldBe(12);
            reads.ShouldBe(12);
            AssertWork(session, before, 12);
        }
        finally { database.Store.OnLabelEntryRead = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Label scans charge duplicates and stop at LIMIT without reading ahead (#1746)")]
    [InlineData("MATCH (n:Keep) RETURN 1 LIMIT 1", 1, 1)]
    [InlineData("MATCH (n:Keep|Other) RETURN 1 LIMIT 1", 1, 2)]
    [InlineData("MATCH (n:Keep|Both) RETURN 1", 5, 10)]
    public async Task Execute_LabelScan_ShouldChargeOnlyVisitedPostingsAsync(string query, int rows, int postings)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("label-scan", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "FOR k IN [0,1,2,3,4] INSERT (:Keep:Both)");
        await GraphStatements.RunAsync(session, "INSERT (:Other), (:Other)");
        long before = database.Store.LabelEntriesVisited;
        long decoded = database.Store.NodeRecordsDecoded;
        int reads = 0;
        database.Store.OnLabelEntryRead = () => reads++;

        // Act
        int returned;
        try { returned = (await GraphStatements.RowsAsync(session, query)).Count; }
        finally { database.Store.OnLabelEntryRead = null; }

        // Assert
        returned.ShouldBe(rows);
        (database.Store.NodeRecordsDecoded - decoded).ShouldBe(rows);
        reads.ShouldBe(postings);
        AssertWork(session, before, postings);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Cancellation on the second label posting stops before decoding its node (#1746)")]
    public async Task Execute_CanceledScan_ShouldChargeTheLastReadAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("label-cancel", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:Keep), (:Keep), (:Keep)");
        long before = database.Store.LabelEntriesVisited;
        long decoded = database.Store.NodeRecordsDecoded;
        using var cancel = new CancellationTokenSource();
        int reads = 0;
        database.Store.OnLabelEntryRead = () => { if (++reads == 2) { cancel.Cancel(); } };

        // Act
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync("MATCH (n:Keep) RETURN 1", cancellationToken: cancel.Token));
        }
        finally { database.Store.OnLabelEntryRead = null; }

        // Assert
        reads.ShouldBe(2);
        (database.Store.NodeRecordsDecoded - decoded).ShouldBe(1);
        AssertWork(session, before, 2);
    }

    private static void AssertWork(GraphDatabaseSession session, long before, int expected)
    {
        (session.Database.Store.LabelEntriesVisited - before).ShouldBe(expected);
        var metrics = session.LastStatementMetrics!;
        metrics.Physical.ShouldBe(expected);
        metrics.Memory.ActiveLeases.ShouldBe(0);
        metrics.Memory.RetainedBytes.ShouldBe(0);
        session.Database.Coordinator.GetOpenContexts().ShouldBeEmpty();
    }
}

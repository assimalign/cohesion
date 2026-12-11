using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphTypeModeTests
{
    private const string prefix = "ALTER CURRENT GRAPH TYPE ";
    private const string definition = "SET {(:A => :I {p :: INT64}),(:B => {q :: INT64}),(:Spare =>),(:A)-[:R => {r :: INT64}]->(:B)}";
    private const string conforming = "INSERT (:A:I {p:1})-[:R {r:2}]->(:B {q:3}),(:Spare)";

    [Theory(DisplayName = "Cohesion Test [Graph] - Close: the first undescribed element leaves the type open and writable")]
    [InlineData("INSERT ()", "Node", "identifies")]
    [InlineData("INSERT (:Other)", "Node", "Other")]
    [InlineData("INSERT (:A:I:Extra)", "Node", "Extra")]
    [InlineData("INSERT (:B:I)", "Node", "I")]
    [InlineData("INSERT (:B {p:7})", "Node", "p")]
    [InlineData("INSERT (:A:I)-[:Unknown]->(:B)", "Relationship", "Unknown")]
    [InlineData("INSERT (:A:I)-[:R {q:7}]->(:B)", "Relationship", "q")]
    public async Task CloseGraphTypeAsync_UndescribedMember_ShouldPreserveAvailabilityAsync(string write, string element, string rule)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("close", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var schema = GraphSchema.Open(database, session);
        await session.ExecuteAsync(prefix + definition, cancellationToken: token);
        await session.ExecuteAsync(write, cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await schema.CloseGraphTypeAsync(token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        error.Message.ShouldContain(element, Case.Sensitive);
        error.Message.ShouldContain(rule, Case.Sensitive);
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        (await schema.GetGraphTypeModeAsync(token)).ShouldBe(GraphTypeMode.Open);
        await session.ExecuteAsync(write, cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - SET CLOSED: existing property, label and endpoint violations keep the previous type")]
    [InlineData("INSERT (:A)", "(:A => :I)", "Node", "I")]
    [InlineData("INSERT (:A {p:'text'})", "(:A => {p :: INT64})", "Node", "p")]
    [InlineData("INSERT (:A)", "(:A => {p :: INT64 NOT NULL})", "Node", "p")]
    [InlineData("INSERT (:A)-[:R]->(:B)", "(:A =>),(:B =>),(:B)-[:R =>]->(:A)", "Relationship", "R")]
    [InlineData("INSERT (:A)-[:R {r:'text'}]->(:A)", "(:A =>),(:A)-[:R => {r :: INT64}]->(:A)", "Relationship", "r")]
    public async Task Execute_CombinedCloseWithStrongerRules_ShouldRollBackDefinitionAndModeAsync(
        string write, string elements, string element, string rule)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("set-closed", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(prefix + "SET {}", cancellationToken: token);
        await session.ExecuteAsync(write, cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(prefix + "SET {" + elements + "} CLOSED", cancellationToken: token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        error.Message.ShouldContain(element, Case.Sensitive);
        error.Message.ShouldContain(rule, Case.Sensitive);
        var row = (await GraphCatalogIntrospectionTests.Rows(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem();
        row[1].ShouldBe("OPEN");
        row[2].ShouldBe(prefix + "SET {}");
        await session.ExecuteAsync(write, cancellationToken: token);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Mode: absent, set empty and dropped types retain their distinct behavior")]
    public async Task ChangeGraphTypeModeAsync_AbsentAndEmpty_ShouldKeepDistinctStatesAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("mode", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var schema = GraphSchema.Open(database, session);

        // Act / Assert
        await schema.OpenGraphTypeAsync(token);
        (await schema.GetGraphTypeModeAsync(token)).ShouldBeNull();
        (await Should.ThrowAsync<DatabaseException>(async () => await schema.CloseGraphTypeAsync(token)))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
        await schema.SetGraphTypeAsync(GraphType.Create(), token);
        (await schema.GetGraphTypeModeAsync(token)).ShouldBe(GraphTypeMode.Open);
        await schema.CloseGraphTypeAsync(token);
        await schema.CloseGraphTypeAsync(token);
        (await Should.ThrowAsync<DatabaseException>(async () =>
            await database.CreateNodeAsync(session, [], cancellationToken: token))).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03014");
        await schema.DropGraphTypeAsync([], [], token);
        (await schema.GetGraphTypeModeAsync(token)).ShouldBe(GraphTypeMode.Closed);
        await schema.DropGraphTypeAsync(token);
        (await schema.GetGraphTypeModeAsync(token)).ShouldBeNull();
        await database.CreateNodeAsync(session, [], cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Mode: typed and text changes use schema autocommit")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ChangeGraphTypeModeAsync_ExplicitTransaction_ShouldRefuseAsync(bool typed, bool close)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("mode-ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var schema = GraphSchema.Open(database, session);
        await session.ExecuteAsync(prefix + definition + (close ? "" : " CLOSED"), cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (!typed) { await session.ExecuteAsync(prefix + (close ? "CLOSED" : "OPEN"), cancellationToken: token); }
            else if (close) { await schema.CloseGraphTypeAsync(token); }
            else { await schema.OpenGraphTypeAsync(token); }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04025");
        await transaction.RollbackAsync(token);
        (await schema.GetGraphTypeModeAsync(token)).ShouldBe(close ? GraphTypeMode.Open : GraphTypeMode.Closed);
    }

    public static TheoryData<bool, string> Tightenings
    {
        get
        {
            var cases = new TheoryData<bool, string>();
            foreach (bool typed in new[] { false, true })
            {
                foreach (string change in new[] { "node", "edge", "nodeProperty", "edgeProperty", "implied", "setEmpty" })
                { cases.Add(typed, change); }
            }
            return cases;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Closed type: removing a rule used by data preserves the complete previous type")]
    [MemberData(nameof(Tightenings))]
    public async Task ChangeGraphTypeAsync_ClosedTightening_ShouldCheckStoredMembersAsync(bool typed, string change)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-change", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var schema = GraphSchema.Open(database, session);
        await session.ExecuteAsync(prefix + definition + " CLOSED", cancellationToken: token);
        await session.ExecuteAsync(conforming, cancellationToken: token);
        var before = (await GraphCatalogIntrospectionTests.Rows(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem();

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (!typed)
            {
                string command = change switch
                {
                    "node" => "DROP {(:Spare =>)}", "edge" => "DROP {()-[:R =>]->()}",
                    "nodeProperty" => "ALTER {(:A => :I)}", "edgeProperty" => "ALTER {(:A)-[:R =>]->(:B)}",
                    "implied" => "ALTER {(:A => {p :: INT64})}", _ => "SET {}",
                };
                await session.ExecuteAsync(prefix + command, cancellationToken: token);
            }
            else
            {
                switch (change)
                {
                    case "node": await schema.DropGraphTypeAsync(["Spare"], [], token); break;
                    case "edge": await schema.DropGraphTypeAsync([], ["R"], token); break;
                    case "nodeProperty": await schema.AlterGraphTypeAsync(GraphType.Create([GraphNodeType.Create("A", ["I"])]), token); break;
                    case "edgeProperty": await schema.AlterGraphTypeAsync(GraphType.Create(edgeTypes: [GraphEdgeType.Create("R", "A", "B")]), token); break;
                    case "implied": await schema.AlterGraphTypeAsync(GraphType.Create([GraphNodeType.Create("A", properties: [GraphPropertyType.Create("p", DatabaseType.Int64)])]), token); break;
                    default: await schema.SetGraphTypeAsync(GraphType.Create(), token); break;
                }
            }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
        (await GraphCatalogIntrospectionTests.Rows(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem().ShouldBe(before);
        await session.ExecuteAsync(conforming, cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Closed type: widening and unused removals publish while preserving mode")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeGraphTypeAsync_ConformingChanges_ShouldPreserveClosedModeAsync(bool typed)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-widen", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var schema = GraphSchema.Open(database, session);
        await session.ExecuteAsync(prefix + "SET {(:A => :I {p :: INT64}),(:B => :I {p :: INT64})} CLOSED", cancellationToken: token);
        await session.ExecuteAsync("INSERT (:A:B:I {p:4})", cancellationToken: token);

        // Act
        if (typed)
        {
            await schema.AddGraphTypeAsync(GraphType.Create([GraphNodeType.Create("Unused")]), token);
            await schema.AlterGraphTypeAsync(GraphType.Create([GraphNodeType.Create("A", properties: [GraphPropertyType.Create("added", DatabaseType.String)])]), token);
            await schema.DropGraphTypeAsync(["Unused"], [], token);
        }
        else
        {
            await session.ExecuteAsync(prefix + "ADD {(:Unused =>)}", cancellationToken: token);
            await session.ExecuteAsync(prefix + "ALTER {(:A => {added :: STRING})}", cancellationToken: token);
            await session.ExecuteAsync(prefix + "DROP {(:Unused =>)}", cancellationToken: token);
        }

        // Assert
        (await schema.GetGraphTypeModeAsync(token)).ShouldBe(GraphTypeMode.Closed);
        await session.ExecuteAsync("INSERT (:A:B:I {p:4,added:'yes'})", cancellationToken: token);
        await session.ExecuteAsync(prefix + "SET {} OPEN", cancellationToken: token);
        await session.ExecuteAsync("INSERT (:Widened)", cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Close: each validation charge enforces its budget and releases the grant")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseGraphTypeAsync_BoundedScan_ShouldRequireWorkAndMemoryChargesAsync(bool work)
    {
        // Arrange: measure the schema-only cost with one scan charge disabled, then apply that limit to a fresh copy.
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("close-budget", new());
        long limit = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            var database = await engine.CreateDatabaseAsync("graph" + pass, token);
            await using var session = await database.CreateSessionAsync(token);
            var schema = GraphSchema.Open(database, session);
            await session.ExecuteAsync(prefix + "SET {(:N => {p :: STRING})}", cancellationToken: token);
            var properties = new Dictionary<string, object?> { ["p"] = new string('x', 3000) };
            for (int i = 0; i < 32; i++) { await database.CreateNodeAsync(session, ["N"], properties, token); }
            bool skip = pass != 1;
            database.Catalog.SkipClosedValidationWorkCharge = work && skip;
            database.Catalog.SkipClosedValidationMemoryCharge = !work && skip;
            var limits = pass == 0 ? null : work ? new GraphQueryLimits { WorkUnits = limit } : new GraphQueryLimits { MemoryBytes = limit };
            var close = limits is null ? GraphQueryRequest.FromGql(prefix + "CLOSED") : GraphQueryRequest.FromGql(prefix + "CLOSED", null, limits);

            // Act
            DatabaseException? failure = null;
            try { await session.ExecuteAsync(close, token); }
            catch (DatabaseException error) { failure = error; }

            // Assert
            var metrics = session.LastStatementMetrics!;
            metrics.Memory.ActiveLeases.ShouldBe(0);
            metrics.Memory.RetainedBytes.ShouldBe(0);
            if (pass == 1)
            {
                RequireBudgetRefusal(failure);
                (await schema.GetGraphTypeModeAsync(token)).ShouldBe(GraphTypeMode.Open);
                await database.CreateNodeAsync(session, ["New"], cancellationToken: token);
            }
            else
            {
                failure.ShouldBeNull();
                (await schema.GetGraphTypeModeAsync(token)).ShouldBe(GraphTypeMode.Closed);
                if (pass == 0) { limit = work ? metrics.Consumed : metrics.Memory.PeakRetainedBytes; }
                else { Should.Throw<ShouldAssertException>(() => RequireBudgetRefusal(failure)); }
            }

            void RequireBudgetRefusal(DatabaseException? error)
                => error.ShouldNotBeNull().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(work ? "CG05004" : "CG05020");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closed type: explicit token, index and constraint DDL leave membership unchanged")]
    public async Task Execute_ExplicitTokenDdl_ShouldAdmitSchemaAndRefuseDataAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-tokens", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(prefix + "SET {} CLOSED", cancellationToken: token);

        // Act
        await session.ExecuteAsync("CREATE LABEL Manual", cancellationToken: token);
        await session.ExecuteAsync("CREATE RELATIONSHIP TYPE Manual", cancellationToken: token);
        await session.ExecuteAsync("CREATE INDEX idx FOR (n:Indexed) ON (n.p)", cancellationToken: token);
        await session.ExecuteAsync("CREATE CONSTRAINT req FOR (n:Constrained) REQUIRE n.p IS NOT NULL", cancellationToken: token);

        // Assert
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("INSERT (:Constrained {p:1})", cancellationToken: token));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03014");
        await session.ExecuteAsync(prefix + "OPEN", cancellationToken: token);
        await session.ExecuteAsync("INSERT (:Constrained {p:1})", cancellationToken: token);
    }
}

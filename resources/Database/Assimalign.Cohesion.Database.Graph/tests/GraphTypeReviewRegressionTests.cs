using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphTypeReviewRegressionTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - graph type changes skip unchanged and relaxed owner postings (#1806)")]
    [InlineData("add")]
    [InlineData("relax")]
    [InlineData("drop")]
    [InlineData("edge")]
    [InlineData("same")]
    public async Task ChangeGraphTypeAsync_UnaffectedMembers_ShouldAvoidScanAsync(string change)
    {
        // Arrange: each owner grows beyond a statement's work budget after publication.
        await using var engine = GraphDatabaseEngine.Create("types", new() { QueryWorkBudget = 32, StorageStrategy = new FaultInjectingJournalStorageStrategy() });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string node = "(:N => :Implied {p :: INT64 NOT NULL})";
        const string other = "(:Other =>)";
        const string edge = "(:N)-[:R =>]->(:Other)";
        const string original = node + ", " + other + ", " + edge;
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {" + original + "}");
        for (int i = 0; i < 48; i++)
        {
            await database.CreateNodeAsync(session, ["N", "Implied"], new Dictionary<string, object?> { ["p"] = 1L }, CancellationToken.None);
            await database.CreateNodeAsync(session, ["Other"], cancellationToken: CancellationToken.None);
        }
        long decoded = database.Store.NodeRecordsDecoded;
        var stages = new List<string>();
        database.Catalog.AfterGraphTypeMutation = stages.Add;

        // Act
        try
        {
            switch (change)
            {
                case "add": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {(:Empty =>)}", CancellationToken.None); break;
                case "relax": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {(:N => {p :: INT64})}", CancellationToken.None); break;
                case "drop": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Other =>), ()-[:R =>]->()}", CancellationToken.None); break;
                case "edge": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {(:N)-[:R =>]->(:N)}", CancellationToken.None); break;
                default: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {" + original + "}"); break;
            }
        }
        finally { database.Catalog.AfterGraphTypeMutation = null; }

        // Assert: no member or unrelated node was decoded and unchanged records stayed put.
        database.Store.NodeRecordsDecoded.ShouldBe(decoded);
        stages.ShouldNotContain("marker");
        stages.ShouldNotContain("node:Other");
        if (change != "relax") { stages.ShouldNotContain("node:N"); }
        if (change is "add" or "same" or "relax") { stages.ShouldNotContain("edge:R"); }
        if (change == "same") { stages.ShouldNotContain("tombstones"); }
        var expected = change switch
        {
            "add" => original + ", (:Empty =>)",
            "relax" => "(:N => {p :: INT64}), " + other + ", " + edge,
            "drop" => node,
            "edge" => node + ", " + other + ", (:N)-[:R =>]->(:N)",
            _ => original,
        };
        var parsed = (GqlQueryStatement)new GqlQueryParser().Parse("ALTER CURRENT GRAPH TYPE SET {" + expected + "}");
        string canonical = parsed.GqlExpression.ToString();
        (await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2].ShouldBe(canonical);
        if (change == "relax")
        {
            await session.DisposeAsync();
            await database.DisposeAsync();
            database = await engine.OpenDatabaseAsync("graph", CancellationToken.None);
            await using var reopened = await database.CreateSessionAsync(CancellationToken.None);
            (await GraphStatements.RowsAsync(reopened, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2].ShouldBe(canonical);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Snapshot writes conflict only for their added changed or removed node rule (#1806)")]
    [InlineData("add", true)]
    [InlineData("change", true)]
    [InlineData("remove", true)]
    [InlineData("unchanged", false)]
    public async Task CreateNodeAsync_TypePublication_ShouldCheckSelectedRuleAsync(string change, bool conflict)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var ddl = await database.CreateSessionAsync(CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(ddl, "CREATE LABEL N", CancellationToken.None);
        if (change != "add") { await GraphStatements.RunAsync(ddl, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", CancellationToken.None); }
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        switch (change)
        {
            case "add": await GraphStatements.RunAsync(ddl, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", CancellationToken.None); break;
            case "change": await GraphStatements.RunAsync(ddl, "ALTER CURRENT GRAPH TYPE ALTER {(:N => {p :: INT64})}", CancellationToken.None); break;
            case "remove": await GraphStatements.RunAsync(ddl, "ALTER CURRENT GRAPH TYPE DROP {(:N =>)}"); break;
            default: await GraphStatements.RunAsync(ddl, "ALTER CURRENT GRAPH TYPE ADD {(:Other =>)}", CancellationToken.None); break;
        }

        // Act / Assert
        if (conflict)
        {
            var error = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
                await database.CreateNodeAsync(writer, ["N"], cancellationToken: CancellationToken.None));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04007");
            await transaction.RollbackAsync(CancellationToken.None);
        }
        else
        {
            await database.CreateNodeAsync(writer, ["N"], cancellationToken: CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - SET of an empty type charges each unpurged version once (#1806)")]
    public async Task SetGraphTypeAsync_UnpurgedVersions_ShouldUseOneDecodeGrantAsync()
    {
        // Arrange: pin the first versions until a second declaration of every element commits.
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = GraphDatabaseEngine.Create("types", new() { StorageStrategy = strategy,
            MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        string name = new('p', 100);
        string Definition(bool required)
        {
            string property = name + " :: INT64" + (required ? " NOT NULL" : "");
            return "ALTER CURRENT GRAPH TYPE SET {(:N => {" + property + "}), (:N)-[:R => {" + property + "}]->(:N)}";
        }
        await GraphStatements.RunAsync(session, Definition(false));
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await GraphStatements.RunAsync(session, Definition(true));
        // Both versions of kinds 7/8 are physically retained; count the single load before SET.
        long onePass = 0;
        database.Catalog.GetGraphType(pin.Context.Snapshot, bytes => onePass += bytes).ShouldNotBeNull();
        onePass.ShouldBeGreaterThan(10_000);
        onePass.ShouldBeLessThan(30_000 - 512);

        // Act: exactly the one-load grant, including route and candidate capacity.
        engine.EngineOptions.QueryMemoryBudget = onePass + 512;
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}");

        // Assert
        session.LastStatementMetrics!.Memory.PeakRetainedBytes.ShouldBeLessThanOrEqualTo(onePass + 512);
        session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
        engine.EngineOptions.QueryMemoryBudget = 1048576;
        (await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2].ShouldBe("ALTER CURRENT GRAPH TYPE SET {}");
        await pin.RollbackAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - identifying and implied labels cannot overlap in a complete type (#1806)")]
    [InlineData("set")]
    [InlineData("add")]
    [InlineData("alter")]
    public async Task ChangeGraphTypeAsync_IdentifyingImpliedOverlap_ShouldRefuseAsync(string verb)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:A =>), (:B =>)}", CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            string body = verb switch
            {
                "set" => "SET {(:A => :B), (:B =>)}",
                "add" => "ADD {(:C => :B)}",
                _ => "ALTER {(:A => :B)}",
            };
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE " + body);
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
        error.Message.ShouldBe("Label 'B' is both an identifying and an implied label.");
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.Select(node => node.Label).ShouldBe(["A", "B"]);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - GQL token drops refuse graph type dependencies (#1806)")]
    [InlineData("N", false)]
    [InlineData("I", false)]
    [InlineData("R", true)]
    public async Task DropDefinitionAsync_TypeDependency_ShouldRefuseAsync(string name, bool relationship)
    {
        // Arrange: no entity uses these tokens.
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => :I), (:N)-[:R =>]->(:N)}", CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await session.ExecuteAsync("DROP " + (relationship ? "RELATIONSHIP TYPE " : "LABEL ") + name, cancellationToken: CancellationToken.None);
        });

        // Assert: the existing in-use refusal, tokens and type all survive.
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).Select(label => (string)label[2]!).ShouldBe(["I", "N"]);
        (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None)).ShouldHaveSingleItem()[2].ShouldBe("R");
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}");
        if (relationship) { await GraphStatements.RunAsync(session, $"DROP RELATIONSHIP TYPE {name}", CancellationToken.None); }
        else { await GraphStatements.RunAsync(session, $"DROP LABEL {name}", CancellationToken.None); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - graph types honor ownership of identifying implied and relationship definitions (#1806)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SetGraphTypeAsync_SchemaOwnedDefinition_ShouldRefuseAsync(int kind)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var id = Guid.NewGuid();
        if (kind == 2) { await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveRelationshipTypeAsync(new(id, "Owned", DatabaseObjectOwner.Schema, "Application"), context, CancellationToken.None), CancellationToken.None); }
        else { await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(new(id, "Owned", DatabaseObjectOwner.Schema, "Application"), context, CancellationToken.None), CancellationToken.None); }
        string type = "ALTER CURRENT GRAPH TYPE SET " + (kind switch
        {
            0 => "{(:Owned =>)}",
            1 => "{(:N => :Owned)}",
            _ => "{(:N =>), (:N)-[:Owned =>]->(:N)}",
        });

        // Act
        var error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, type, CancellationToken.None));

        // Assert
        error.ObjectName.ShouldBe("Owned");
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldBeNull();
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldNotContain(label => Equals(label[2], "N"));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - graph type and independent property types reject conflicts in either order (#1806)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetGraphTypeAsync_ConflictingPropertyRule_ShouldRefuseBothOrdersAsync(bool typeFirst)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None);
        const string type = "ALTER CURRENT GRAPH TYPE SET {(:N => {p :: INT64})}";
        ValueTask Rule() => GraphStatements.RunAsync(session, "CREATE CONSTRAINT p_type FOR (n:N) REQUIRE n.p IS :: STRING");
        if (typeFirst) { await GraphStatements.RunAsync(session, type, CancellationToken.None); }
        else { await Rule(); }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (typeFirst) { await Rule(); }
            else { await GraphStatements.RunAsync(session, type, CancellationToken.None); }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03009");
        await database.CreateNodeAsync(session, ["N"], new Dictionary<string, object?> { ["p"] = typeFirst ? 1L : "ok" }, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - typed label write pins one decoded declaration for snapshot and latest (#1806)")]
    public async Task GetNodeTypeForWrite_TypedLabel_ShouldDecodeCandidateOnceAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        int reads = 0;
        database.Catalog.BeforeRecordRead = () => reads++;

        // Act
        string? selectedLabel;
        try { selectedLabel = database.Catalog.GetNodeTypeForWrite("N", transaction.Context.Snapshot, database.LatestSnapshot(transaction.Context))?.IdentifyingLabel; }
        finally { database.Catalog.BeforeRecordRead = null; }

        // Assert
        reads.ShouldBe(1);
        selectedLabel.ShouldBe("N");
        await transaction.RollbackAsync(CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - queued ReadCommitted writer refreshes after type DDL commits (#1806)")]
    public async Task CreateNodeAsync_QueuedBehindDdl_ShouldValidateRefreshedTypeAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var ddl = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        database.Catalog.AfterGraphTypeMutation = stage =>
        {
            if (stage != "node:N") { return; }
            entered.Set();
            release.Wait(token);
        };
        using var waits = RecordLockWaits();
        var ddlTask = Task.Run(async () => await GraphStatements.RunAsync(ddl, "ALTER CURRENT GRAPH TYPE SET {(:N => {p :: INT64 NOT NULL})}", token), token);
        Task<Protocol.GraphNode>? queued = null;
        try
        {
            entered.Wait(token);
            queued = database.CreateNodeAsync(writer, ["N"], cancellationToken: token).AsTask();
            AssertWriterWait(waits);
            queued.IsCompleted.ShouldBeFalse();
        }
        finally { release.Set(); }

        // Act
        try
        {
            await ddlTask;
            var error = await Should.ThrowAsync<DatabaseException>(async () => await queued!);
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        }
        finally { database.Catalog.AfterGraphTypeMutation = null; }

        // Assert: the refreshed rule was used rather than a stale-snapshot CG04007 or a bypass.
        await transaction.RollbackAsync(token);
        await database.CreateNodeAsync(writer, ["N"], new Dictionary<string, object?> { ["p"] = 1L }, token);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - selective DROP names consume statement work (#1806)")]
    public async Task DropGraphTypeAsync_ManyNames_ShouldChargeWorkAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var names = Enumerable.Range(0, 30).Select(i => "N" + i).ToArray();
        string body = "{" + string.Join(", ", names.Select(name => $"(:{name} =>)")) + "}";
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET " + body);
        engine.EngineOptions.QueryWorkBudget = 20;

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP " + body));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05004");
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        engine.EngineOptions.QueryWorkBudget = 1000;
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.Count.ShouldBe(30);
    }

    internal static EventSourceRecorder RecordLockWaits()
        => new(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);

    internal static void AssertWriterWait(EventSourceRecorder recorder)
        => recorder.Events.ShouldContain(item => item.EventName == "LockWaitStart" && item.Payload != null
            && Equals(item.Payload[2], "Database") && Equals(item.Payload[3], "Exclusive"));
}

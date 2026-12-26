using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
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
public sealed class GraphTypeTests
{
    private const string personType = "ALTER CURRENT GRAPH TYPE SET {(:Person => :Entity {name :: STRING NOT NULL, age :: INT64}), (:Place =>), (:Person)-[:VISITS => {count :: INT64 NOT NULL}]->(:Place)}";

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph type publication defers and services its checkpoint through catalog apply (#1283, #1806)")]
    public async Task SetGraphTypeAsync_CatalogWriteInFlight_ShouldDeferAndReleaseCheckpoint()
    {
        // Arrange: arm the storage callback after the marker, so the held bracket
        // belongs to the new graph-type node record rather than a label definition.
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var engine = GraphDatabaseEngine.Create("type-checkpoint", new()
        {
            CheckpointJournalSize = 0,
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("graph", ceiling.Token);
        await using var session = await database.CreateSessionAsync(ceiling.Token);
        await GraphStatements.CurrentAsync(session, ceiling.Token);
        var storage = database.DataStorage;
        var source = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions");
        using var recorder = new EventSourceRecorder(source, EventLevel.Verbose);
        Action? original = storage.OnCheckpointNeeded;
        bool serviced = false;
        database.Catalog.AfterGraphTypeMutation = stage =>
        {
            if (stage == "marker")
            {
                storage.OnCheckpointNeeded = () =>
                {
                    // Keep the engine worker asleep until the checkpoint assertions finish.
                    storage.OnCheckpointNeeded = null;
                    entered.Set();
                    release.Wait(ceiling.Token);
                };
                storage.CheckpointJournalSize = 1;
            }
            if (stage == "node:N") { serviced = !storage.IsCheckpointDue(TimeSpan.FromHours(1)); }
        };
        var writing = Task.Factory.StartNew(() =>
            GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", ceiling.Token).GetAwaiter().GetResult(),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            entered.Wait(ceiling.Token);

            // Act: the worker requests a checkpoint while the physical catalog write holds admission.
            database.Coordinator.TryCheckpoint(TimeSpan.Zero, ceiling.Token).ShouldBeFalse();
            release.Set();
            await writing.WaitAsync(ceiling.Token);

            // Assert: apply disposal serviced the deferred request before returning to publication.
            serviced.ShouldBeTrue();
            database.Coordinator.TryCheckpoint(TimeSpan.Zero, ceiling.Token).ShouldBeTrue();
            (await GraphStatements.CurrentAsync(session, ceiling.Token))!.Nodes.ShouldHaveSingleItem().Label.ShouldBe("N");
            recorder.Events.ShouldContain(e => e.EventId == 21 && Equals(e.Payload![0], (string)storage.Name) &&
                Equals(e.Payload[1], "Statement"));
            recorder.Events.ShouldNotContain(e => e.EventId == 0);
        }
        finally
        {
            release.Set();
            try { await writing.WaitAsync(ceiling.Token); }
            finally
            {
                database.Catalog.AfterGraphTypeMutation = null;
                storage.OnCheckpointNeeded = original;
                storage.CheckpointJournalSize = 0;
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: immutable declarations copy inputs and refuse malformed shapes")]
    public void Create_MutableInputs_ShouldCopyAndValidateDeclarations()
    {
        // Arrange
        var labels = new[] { "Entity" };
        var properties = new[] { GraphPropertyTypeDeclaration.Create("name", DatabaseType.String, true) };
        var node = GraphNodeTypeDeclaration.Create("Person", labels, properties);
        var nodes = new[] { node };
        var type = GraphTypeDeclaration.Create(nodes);

        // Act
        labels[0] = "Changed";
        properties[0] = GraphPropertyTypeDeclaration.Create("other", DatabaseType.Int64);
        nodes[0] = GraphNodeTypeDeclaration.Create("Other");

        // Assert
        type.NodeTypes.ShouldHaveSingleItem().ShouldBeSameAs(node);
        node.ImpliedLabels.ShouldBe(["Entity"]);
        node.Properties.ShouldHaveSingleItem().Name.ShouldBe("name");
        Should.Throw<ArgumentException>(() => GraphNodeTypeDeclaration.Create("Person", ["Person"]));
        Should.Throw<ArgumentException>(() => GraphNodeTypeDeclaration.Create("Person", ["X", "X"]));
        Should.Throw<ArgumentException>(() => GraphTypeDeclaration.Create([node, node]));
        Should.Throw<ArgumentException>(() => GraphPropertyTypeDeclaration.Create("p", DatabaseType.Guid));
        Should.Throw<ArgumentException>(() => GraphNodeTypeDeclaration.Create("Person", properties: [null!]));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: empty add alter and selective-drop fragments preserve absence and existing declarations")]
    public async Task ChangeGraphTypeAsync_EmptyFragments_ShouldPreserveCurrentStateAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        await EmptyChanges();
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldBeNull();
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", CancellationToken.None);
        await EmptyChanges();
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.ShouldHaveSingleItem().Label.ShouldBe("N");

        async Task EmptyChanges()
        {
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {}", CancellationToken.None);
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {}", CancellationToken.None);
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {}", CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: set add alter selective drop and reopen preserve complete declarations")]
    public async Task SetGraphTypeAsync_ReopenAndMutations_ShouldRoundTripAsync()
    {
        // Arrange
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = GraphDatabaseEngine.Create("types", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldBeNull();

        // Act
        await GraphStatements.RunAsync(session, personType, CancellationToken.None);
        await session.DisposeAsync();
        await database.DisposeAsync();
        database = await engine.OpenDatabaseAsync("graph", CancellationToken.None);
        await using var reopened = await database.CreateSessionAsync(CancellationToken.None);

        // Assert
        var type = (await GraphStatements.CurrentAsync(reopened, CancellationToken.None))!;
        type.Nodes.Select(item => item.Label).ShouldBe(["Person", "Place"]);
        type.Nodes[0].ImpliedLabels.ShouldBe(["Entity"]);
        type.Nodes[0].Properties.Select(item => (item.Name, item.Type, item.Required)).ShouldBe([("age", GqlSchemaPropertyType.Int64, false), ("name", GqlSchemaPropertyType.String, true)]);
        var edge = type.Edges.ShouldHaveSingleItem();
        (edge.Type, edge.Source, edge.Target).ShouldBe(("VISITS", "Person", "Place"));
        edge.Properties.ShouldHaveSingleItem().Required.ShouldBeTrue();
        await GraphStatements.RunAsync(reopened, "ALTER CURRENT GRAPH TYPE ADD {(:Extra =>)}", CancellationToken.None);
        await GraphStatements.RunAsync(reopened, "ALTER CURRENT GRAPH TYPE ALTER {(:Extra => :Entity)}", CancellationToken.None);
        (await GraphStatements.CurrentAsync(reopened, CancellationToken.None))!.Nodes[0].ImpliedLabels.ShouldBe(["Entity"]);
        await GraphStatements.RunAsync(reopened, "ALTER CURRENT GRAPH TYPE DROP {(:Person =>), (:Extra =>), ()-[:VISITS =>]->()}", CancellationToken.None);
        (await GraphStatements.CurrentAsync(reopened, CancellationToken.None))!.Nodes.ShouldHaveSingleItem().Label.ShouldBe("Place");
        await GraphStatements.RunAsync(reopened, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
        (await GraphStatements.CurrentAsync(reopened, CancellationToken.None)).ShouldNotBeNull().Nodes.ShouldBeEmpty();
        (await GraphStatements.RowsAsync(reopened, "SHOW LABELS", CancellationToken.None)).ShouldContain(item => Equals(item[2], "Person"));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: open semantics enforce node rules through every write path")]
    [InlineData("INSERT (:Person {name:'A'})", "CG03012")]
    [InlineData("INSERT (:Person:Entity)", "CG03003")]
    [InlineData("INSERT (:Person:Entity {name:1})", "CG03003")]
    [InlineData("INSERT (:Person:Entity {name:'A',age:'bad'})", "CG03003")]
    [InlineData("MATCH (n:Person) SET n.name=1", "CG03003")]
    [InlineData("MATCH (n:Person) SET n.name=NULL", "CG03003")]
    [InlineData("MATCH (n:Person) SET n={}", "CG03003")]
    [InlineData("MATCH (n:Person) REMOVE n.name", "CG03003")]
    [InlineData("MATCH (n:Person) REMOVE n:Entity", "CG03012")]
    [InlineData("INSERT (n:Other) SET n:Person", "CG03012")]
    [InlineData("MERGE (:Person {name:'B'})", "CG03012")]
    [InlineData("MERGE (n:Person {name:'A'}) ON MATCH SET n.age='bad'", "CG03003")]
    public async Task Execute_NodeTypeViolation_ShouldRollbackAndRemainAvailableAsync(string query, string code)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, personType, CancellationToken.None);
        await session.ExecuteAsync("INSERT (:Person:Entity {name:'A',extra:1})", cancellationToken: CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        (await GraphStatements.RowsAsync(session, "MATCH (n:Person) RETURN n.name")).ShouldHaveSingleItem()[0].ShouldBe("A");
        await session.ExecuteAsync("INSERT (a:Undeclared {unknown:TRUE})-[:UNDECLARED {other:1}]->(a)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT (:Person:Entity {name:'B'})-[:VISITS {count:1}]->(:Place)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("MATCH (n:Person) DETACH DELETE n", cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: typed writes and MERGE final state share label and scalar enforcement")]
    public async Task CreateNodeAsync_NodeType_ShouldValidateAndAllowFinalMergeStateAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, personType, CancellationToken.None);

        // Act / Assert
        var error = await Should.ThrowAsync<DatabaseException>(async () => await database.CreateNodeAsync(session, ["Person"], cancellationToken: CancellationToken.None));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03012");
        await database.CreateNodeAsync(session, ["Person", "Entity"], new Dictionary<string, object?> { ["name"] = "A", ["age"] = 1L }, CancellationToken.None);
        await session.ExecuteAsync("MERGE (n:Person {name:'B'}) ON CREATE SET n:Entity, n.age=2", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("MATCH (n:Person) REMOVE n:Person, n:Entity, n.name", cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: validation streams only owner postings and preserves previous type on refusal")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetGraphTypeAsync_ExistingMembers_ShouldValidateOnlyOwnerAsync(bool invalid)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Old =>)}", CancellationToken.None);
        for (int i = 0; i < 16; i++) { await database.CreateNodeAsync(session, ["Unrelated"], cancellationToken: CancellationToken.None); }
        for (int i = 0; i < 4; i++)
        { await database.CreateNodeAsync(session, invalid && i == 0 ? ["Person"] : ["Person", "Entity"], new Dictionary<string, object?> { ["name"] = "A" }, CancellationToken.None); }
        long decoded = database.Store.NodeRecordsDecoded;

        // Act
        if (invalid)
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, personType, CancellationToken.None));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        }
        else { await GraphStatements.RunAsync(session, personType, CancellationToken.None); }

        // Assert
        (database.Store.NodeRecordsDecoded - decoded).ShouldBe(invalid ? 1 : 4);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.ShouldContain(item => item.Label == (invalid ? "Old" : "Person"));
        await session.ExecuteAsync("INSERT (:Undeclared)", cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: work and memory refusals leave the previous type and grants intact")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetGraphTypeAsync_BudgetExhaustion_ShouldPreserveTypeAsync(bool memory)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new() { QueryWorkBudget = memory ? 100 : 6, QueryMemoryBudget = memory ? 4096 : 1048576 });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
        for (int i = 0; i < 4; i++) { await database.CreateNodeAsync(session, ["N"], cancellationToken: CancellationToken.None); }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", CancellationToken.None));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(memory ? "CG05020" : "CG05004");
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldNotBeNull().Nodes.ShouldBeEmpty();
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: decoded member payloads consume a temporary memory grant")]
    public async Task SetGraphTypeAsync_WideMember_ShouldChargePayloadAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new() { QueryMemoryBudget = 12000 });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
        await database.CreateNodeAsync(session, ["N"], new Dictionary<string, object?> { ["p"] = new string('x', 6000) }, CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => {p :: STRING})}", CancellationToken.None));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05020");
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldNotBeNull().Nodes.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: token discovery consumes work and memory before publication")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetGraphTypeAsync_DiscoveryBudget_ShouldRollbackPartialTokensAsync(bool memory)
    {
        // Arrange
        // The command costs six units, publication and the node cost two and
        // four implied-label checks cost four. Leave four more for discovery.
        await using var engine = GraphDatabaseEngine.Create("types", new() { QueryWorkBudget = memory ? 100 : 16,
            QueryMemoryBudget = memory ? 7000 : 1048576 });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
        var stages = new List<string>();
        database.Catalog.AfterGraphTypeMutation = stage => stages.Add(stage);

        // Act
        DatabaseException error;
        try
        {
            error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => :I1 & I2 & I3 & I4 {p :: STRING})}", CancellationToken.None));
        }
        finally { database.Catalog.AfterGraphTypeMutation = null; }

        // Assert: actual partial discovery precedes refusal, and none of it survives.
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(memory ? "CG05020" : "CG05004");
        stages.Count.ShouldBeGreaterThan(1);
        if (!memory) { stages.ShouldBe(["label:N", "label:I1", "label:I2", "label:I3"]); }
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldNotBeNull().Nodes.ShouldBeEmpty();
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: all mutations refuse explicit transactions with CG04025")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task GraphTypeDdl_ExplicitTransaction_ShouldRefuseAsync(int operation)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, personType, CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            switch (operation)
            {
                case 0: await GraphStatements.RunAsync(session, personType, CancellationToken.None); break;
                case 1: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {}", CancellationToken.None); break;
                case 2: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {}", CancellationToken.None); break;
                default: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Person =>), ()-[:VISITS =>]->()}", CancellationToken.None); break;
            }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04025");
        await transaction.RollbackAsync(CancellationToken.None);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: stale Snapshot writers cannot bypass newly set rules")]
    public async Task CreateNodeAsync_StaleSnapshot_ShouldConflictAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var ddl = await database.CreateSessionAsync(CancellationToken.None);
        await using var stale = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(ddl, "CREATE LABEL Person", CancellationToken.None);
        await using var transaction = await stale.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await GraphStatements.RunAsync(ddl, personType, CancellationToken.None);
        (await GraphStatements.CurrentAsync(stale, CancellationToken.None)).ShouldBeNull();

        // Act
        var error = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await database.CreateNodeAsync(stale, ["Person"], cancellationToken: CancellationToken.None));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04007");
        await transaction.RollbackAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: invalid add alter drop and references preserve the prior type")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ChangeGraphTypeAsync_InvalidOperation_ShouldPreservePreviousAsync(int operation)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, personType, CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            switch (operation)
            {
                case 0: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {(:Person => :Entity {name :: STRING NOT NULL, age :: INT64}), (:Place =>), (:Person)-[:VISITS => {count :: INT64 NOT NULL}]->(:Place)}", CancellationToken.None); break;
                case 1: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {(:New =>)}", CancellationToken.None); break;
                case 2: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Person =>)}", CancellationToken.None); break;
                default: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Absent =>)-[:T =>]->(:Absent)}", CancellationToken.None); break;
            }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Edges.ShouldHaveSingleItem().Type.ShouldBe("VISITS");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: validation sees data committed while waiting for the writer lock")]
    public async Task SetGraphTypeAsync_QueuedBehindWriter_ShouldValidateLatestMembersAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var ddl = await database.CreateSessionAsync(token);
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await database.CreateNodeAsync(writer, ["Person"], cancellationToken: token);
        using var waits = GraphTypeReviewRegressionTests.RecordLockWaits();
        var queued = GraphStatements.RunAsync(ddl, personType, token).AsTask();
        GraphTypeReviewRegressionTests.AssertWriterWait(waits);
        queued.IsCompleted.ShouldBeFalse();

        // Act
        await transaction.CommitAsync(token);
        var error = await Should.ThrowAsync<DatabaseException>(async () => await queued);

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        (await GraphStatements.CurrentAsync(ddl, token)).ShouldBeNull();
        await database.CreateNodeAsync(ddl, ["Person"], cancellationToken: token);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: dropping the type preserves independent named constraints")]
    public async Task DropGraphTypeAsync_IndependentConstraint_ShouldRetainRuleAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, personType, CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT name_required FOR (n:Person) REQUIRE n.name IS NOT NULL");

        // Act
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Person =>), ()-[:VISITS =>]->()}");

        // Assert
        ((await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).SingleOrDefault(row => Equals(row[4], "name_required"))).ShouldNotBeNull();
        var error = await Should.ThrowAsync<DatabaseException>(async () => await database.CreateNodeAsync(session, ["Person"], cancellationToken: CancellationToken.None));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        await database.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["name"] = 1L }, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: oversized declarations refuse before token discovery")]
    public async Task SetGraphTypeAsync_OversizedElement_ShouldPreservePreviousAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, $"ALTER CURRENT GRAPH TYPE SET {{(:Oversized => {{{new string('p', 8192)} :: STRING}})}}", CancellationToken.None));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02009");
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldNotBeNull().Nodes.ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: missing drop-name diagnostics remain bounded without splitting a surrogate pair")]
    public async Task DropGraphTypeAsync_LongMissingName_ShouldBoundDiagnosticAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", CancellationToken.None);
        string name = new string('x', 255) + "😀" + new string('x', 100000);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"ALTER CURRENT GRAPH TYPE DROP {{(:\"{name}\" =>)}}", cancellationToken: CancellationToken.None));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03011");
        error.Message.Length.ShouldBeLessThan(512);
        error.Message.ShouldNotContain("\ud83d", Case.Sensitive);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Graph types: cancellation during owner validation preserves the previous type")]
    public async Task SetGraphTypeAsync_CanceledDuringScan_ShouldPreservePreviousAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Old =>)}", CancellationToken.None);
        await database.CreateNodeAsync(session, ["N"], cancellationToken: CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        int visited = 0;
        database.Store.OnLabelEntryRead = () => { visited++; canceled.Cancel(); };

        // Act
        try
        { await Should.ThrowAsync<OperationCanceledException>(async () => await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N =>)}", canceled.Token)); }
        finally { database.Store.OnLabelEntryRead = null; }

        // Assert
        visited.ShouldBe(1);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.ShouldHaveSingleItem().Label.ShouldBe("Old");
        await database.CreateNodeAsync(session, ["N"], cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Graph types: crash images at each replacement boundary recover the exact previous or committed type")]
    [InlineData("label:Person")]
    [InlineData("label:Entity")]
    [InlineData("label:Place")]
    [InlineData("property:age")]
    [InlineData("property:name")]
    [InlineData("property:count")]
    [InlineData("type:VISITS")]
    [InlineData("tombstones")]
    [InlineData("marker")]
    [InlineData("node:Person")]
    [InlineData("node:Place")]
    [InlineData("edge:VISITS")]
    [InlineData("committed")]
    [InlineData("commit-record")]
    [InlineData("committed-drop")]
    [InlineData("drop")]
    public async Task SetGraphTypeAsync_CrashAtBoundary_ShouldConvergeAsync(string boundary)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("types-crash", new() { StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("source", token);
        await using var session = await database.CreateSessionAsync(token);
        if (boundary != "marker") { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Old =>)}", token); }
        int captured = 0;
        database.Catalog.AfterGraphTypeMutation = stage =>
        {
            if (stage != (boundary == "drop" ? "tombstones" : boundary)) { return; }
            Capture();
            throw new InvalidOperationException("Abandon graph type publication at " + stage);
        };

        // Act
        try
        {
            if (boundary == "committed") { await GraphStatements.RunAsync(session, personType, token); Capture(); }
            else if (boundary == "commit-record")
            {
                FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () => { strategy.CopyDatabase("source", "image"); captured++; };
                await GraphStatements.RunAsync(session, personType, token);
            }
            else if (boundary == "committed-drop") { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Old =>)}", token); Capture(); }
            else
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                {
                    if (boundary == "drop") { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Old =>)}", token); }
                    else { await GraphStatements.RunAsync(session, personType, token); }
                });
                failure.InnerException.ShouldBeOfType<InvalidOperationException>();
            }
        }
        finally { database.Catalog.AfterGraphTypeMutation = null; FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }

        // Assert: recover before cleaning up the source, then reopen the recovered image again.
        captured.ShouldBe(1);
        for (int reopen = 0; reopen < 2; reopen++)
        {
            var image = await engine.OpenDatabaseAsync("image", token);
            await using var reader = await image.CreateSessionAsync(token);
            var recovered = await GraphStatements.CurrentAsync(reader, token);
            if (boundary == "marker") { recovered.ShouldBeNull(); }
            else if (boundary == "committed-drop")
            {
                recovered.ShouldNotBeNull().Nodes.ShouldBeEmpty();
                recovered.Edges.ShouldBeEmpty();
            }
            else
            {
                recovered.ShouldNotBeNull().Nodes.Select(item => item.Label).ShouldBe(boundary is "committed" or "commit-record" ? ["Person", "Place"] : ["Old"]);
                recovered.Edges.Count.ShouldBe(boundary is "committed" or "commit-record" ? 1 : 0);
            }
            (await GraphStatements.RowsAsync(reader, "SHOW LABELS", token)).Select(item => (string)item[2]!).ShouldBe(boundary is "committed" or "commit-record" ? ["Entity", "Old", "Person", "Place"] : boundary == "marker" ? [] : ["Old"]);
            (await GraphStatements.RowsAsync(reader, "SHOW RELATIONSHIP TYPES", token)).Select(item => (string)item[2]!).ShouldBe(boundary is "committed" or "commit-record" ? ["VISITS"] : []);
            var context = await image.Coordinator.BeginAsync(IsolationLevel.Snapshot, token);
            try
            {
                foreach (string property in new[] { "age", "name", "count" })
                { image.Catalog.HasPropertyKey(property, context.Snapshot).ShouldBe(boundary is "committed" or "commit-record", property); }
            }
            finally { await image.Coordinator.RollbackAsync(context, token); }
            await reader.DisposeAsync();
            await image.DisposeAsync();
        }

        void Capture()
        {
            database.DataStorage.WriteBackDirtyPages(int.MaxValue);
            database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            strategy.CopyDatabase("source", "image");
            captured++;
        }
    }
}

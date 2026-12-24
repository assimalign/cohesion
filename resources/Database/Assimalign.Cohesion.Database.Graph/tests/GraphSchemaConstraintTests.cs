using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphSchemaConstraintTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Constraints: creation checks existing nodes and relationships atomically")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CreateConstraintAsync_ExistingData_ShouldValidateBeforeCommitAsync(bool relationship, bool existence)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        string target = relationship ? "()-[n:T]-()" : "(n:N)";
        if (relationship) { await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE T"); }
        else { await GraphStatements.RunAsync(session, "CREATE LABEL N"); }
        string pattern = relationship ? "(a)-[:T {p:'bad'}]->(a)" : "(:N {p:'bad'})";
        await session.ExecuteAsync("INSERT " + pattern);
        var owner = (await GraphStatements.RowsAsync(session, relationship ? "SHOW RELATIONSHIP TYPES" : "SHOW LABELS")).ShouldHaveSingleItem();
        string rule = $"CREATE CONSTRAINT rule FOR {target} REQUIRE n." + (existence ? "missing IS NOT NULL" : "p IS :: INT64");

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(rule));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS")).ShouldBeEmpty();
        if (existence) { (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS")).ShouldNotContain(item => Equals(item[4], "missing")); }
        await session.ExecuteAsync(relationship ? "MATCH ()-[r:T]->() SET r.p=1, r.missing=TRUE" : "MATCH (n:N) SET n.p=1, n.missing=TRUE");
        await session.ExecuteAsync(rule);
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS")).ShouldHaveSingleItem().ShouldBe(new object?[]
        {
            "graph", relationship ? "RELATIONSHIP TYPE" : "LABEL", owner[1], owner[2],
            "rule", existence ? "missing" : "p", existence ? null : "Int64", existence
        });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Constraints: CREATE SET REMOVE MERGE and DELETE share enforcement")]
    [InlineData("INSERT (:N)")]
    [InlineData("INSERT (:N {p:'bad'})")]
    [InlineData("MATCH (n:N) SET n.p='bad'")]
    [InlineData("MATCH (n:N) SET n.p=NULL")]
    [InlineData("MATCH (n:N) SET n={}")]
    [InlineData("MATCH (n:N) REMOVE n.p")]
    [InlineData("INSERT (n:Other) SET n:N")]
    [InlineData("MERGE (:N {k:2})")]
    [InlineData("MERGE (n:N {k:1}) ON MATCH SET n.p='bad'")]
    [InlineData("INSERT ()-[:T]->()")]
    [InlineData("MATCH ()-[r:T]->() SET r.p='bad'")]
    [InlineData("MATCH ()-[r:T]->() REMOVE r.p")]
    [InlineData("MERGE (a:N {k:1})-[r:T {k:2}]->(a)")]
    public async Task Execute_ConstraintViolation_ShouldRollbackEveryWritePathAsync(string query)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        await GraphStatements.RunAsync(session, "CREATE LABEL N");
        await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE T");
        foreach (var (target, prefix) in new[] { ("(n:N)", "node"), ("()-[n:T]-()", "edge") })
        {
            await session.ExecuteAsync($"CREATE CONSTRAINT {prefix}_type FOR {target} REQUIRE n.p IS :: INT64");
            await session.ExecuteAsync($"CREATE CONSTRAINT {prefix}_exists FOR {target} REQUIRE n.p IS NOT NULL");
        }
        await session.ExecuteAsync("INSERT (a:N {k:1,p:1})-[:T {p:1}]->(a)");

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        (await GraphStatements.RowsAsync(session, "MATCH (n:N) RETURN n.p")).ShouldHaveSingleItem()[0].ShouldBe(1L);
        (await GraphStatements.RowsAsync(session, "MATCH ()-[r:T]->() RETURN r.p")).ShouldHaveSingleItem()[0].ShouldBe(1L);
        await session.ExecuteAsync("MATCH (n:N) DETACH DELETE n");
        (await GraphStatements.RowsAsync(session, "MATCH (n) RETURN n")).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS")).Count.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Constraints: typed creates and stale Snapshot writes cannot bypass a new rule")]
    public async Task CreateNodeAsync_NewConstraintAfterSnapshot_ShouldEnforceOrReportConflictAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var writer = await database.CreateSessionAsync();
        await using var stale = await database.CreateSessionAsync();
        await GraphStatements.RunAsync(writer, "CREATE LABEL N");
        await using var transaction = await stale.BeginTransactionAsync(IsolationLevel.Snapshot);
        await GraphStatements.RunAsync(writer, "CREATE CONSTRAINT required FOR (n:N) REQUIRE n.p IS NOT NULL");

        // Act / Assert
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await database.CreateNodeAsync(stale, ["N"]));
        conflict.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04007");
        await transaction.RollbackAsync();
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await database.CreateNodeAsync(writer, ["N"]));
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        var node = await database.CreateNodeAsync(writer, ["N"], new Dictionary<string, object?> { ["p"] = 1L });
        await GraphStatements.RunAsync(writer, "CREATE RELATIONSHIP TYPE T");
        await GraphStatements.RunAsync(writer, "CREATE CONSTRAINT edge_required FOR ()-[n:T]-() REQUIRE n.p IS NOT NULL");
        var edgeFailure = await Should.ThrowAsync<DatabaseException>(async () => await database.CreateRelationshipAsync(writer, node.Id, node.Id, "T"));
        edgeFailure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        await database.CreateRelationshipAsync(writer, node.Id, node.Id, "T", new Dictionary<string, object?> { ["p"] = true });
        (await database.DeleteNodeAsync(writer, node.Id)).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Constraints: creation validates data committed while waiting for the writer lock")]
    public async Task CreateConstraintAsync_QueuedBehindInvalidData_ShouldRefuseCreationAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var ddl = await database.CreateSessionAsync(timeout.Token);
        await GraphStatements.RunAsync(ddl, "CREATE LABEL N", timeout.Token);
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
        await database.CreateNodeAsync(writer, ["N"], cancellationToken: timeout.Token);
        var queued = GraphStatements.RunAsync(ddl, "CREATE CONSTRAINT required FOR (n:N) REQUIRE n.p IS NOT NULL", timeout.Token).AsTask();
        queued.IsCompleted.ShouldBeFalse();

        // Act
        await transaction.CommitAsync(timeout.Token);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await queued);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        (await GraphStatements.RowsAsync(ddl, "SHOW CONSTRAINTS", timeout.Token)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(ddl, "MATCH (n:N) RETURN n")).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Constraints: named drops preserve other names and independent property rules")]
    public async Task DropConstraintAsync_IndependentRules_ShouldPreserveRemainingEnforcementAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        await GraphStatements.RunAsync(session, "CREATE LABEL N");
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT type FOR (n:N) REQUIRE n.p IS :: INT64");
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT exists FOR (n:N) REQUIRE n.p IS NOT NULL");
        await session.ExecuteAsync("INSERT (:N {p:1})");

        // Act / Assert: dropping existence keeps the type rule, and dropping type keeps existence.
        await GraphStatements.RunAsync(session, "DROP CONSTRAINT exists");
        await session.ExecuteAsync("MATCH (n:N) REMOVE n.p");
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) SET n.p='bad'"));
        await session.ExecuteAsync("MATCH (n:N) SET n.p=2");
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT exists FOR (n:N) REQUIRE n.p IS NOT NULL");
        await GraphStatements.RunAsync(session, "DROP CONSTRAINT type");
        await session.ExecuteAsync("MATCH (n:N) SET n.p='valid'");
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) REMOVE n.p"));
        await session.ExecuteAsync("CREATE CONSTRAINT string_rule FOR (n:N) REQUIRE n.p IS :: STRING");
        await GraphStatements.RunAsync(session, "DROP CONSTRAINT exists");
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS")).ShouldHaveSingleItem()[4].ShouldBe("string_rule");
        var label = (await GraphStatements.RowsAsync(session, "SHOW LABELS")).ShouldHaveSingleItem()[1];
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS")).ShouldHaveSingleItem()
            .ShouldBe(new object?[] { "graph", "LABEL", label, "N", "p", "String", false });
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) SET n.p=1"));
        await session.ExecuteAsync("MATCH (n:N) REMOVE n.p");
        var missing = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "DROP CONSTRAINT exists"));
        missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG01021");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Schema names: indexes and node/relationship constraints share one ordinal namespace")]
    public async Task CreateAsync_SharedNames_ShouldRefuseDuplicatesAndReleaseDroppedNamesAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("names", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        await GraphStatements.RunAsync(session, "CREATE LABEL A");
        await GraphStatements.RunAsync(session, "CREATE LABEL B");
        await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE T");
        await GraphStatements.RunAsync(session, "CREATE INDEX shared FOR (n:A) ON (n.p)");
        var b = (await GraphStatements.RowsAsync(session, "SHOW LABELS")).Single(row => Equals(row[2], "B"))[1];
        var t = (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES")).ShouldHaveSingleItem()[1];

        // Act / Assert
        foreach (Func<ValueTask> duplicate in new Func<ValueTask>[]
        {
            () => GraphStatements.RunAsync(session, "CREATE INDEX shared FOR (n:A) ON (n.p)"),
            () => GraphStatements.RunAsync(session, "CREATE INDEX shared FOR (n:B) ON (n.p)"),
            () => GraphStatements.RunAsync(session, "CREATE CONSTRAINT shared FOR ()-[n:T]-() REQUIRE n.p IS NOT NULL"),
        })
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await duplicate());
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03008");
        }
        await GraphStatements.RunAsync(session, "DROP INDEX shared");
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT shared FOR ()-[n:T]-() REQUIRE n.p IS NOT NULL");
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT Shared FOR (n:A) REQUIRE n.p IS NOT NULL");
        var collision = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "CREATE INDEX shared FOR (n:B) ON (n.q)"));
        collision.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03008");
        ((await GraphStatements.RowsAsync(session, "SHOW INDEXES")).SingleOrDefault(row => Equals(row[3], "shared"))).ShouldBeNull();
        ((await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS")).SingleOrDefault(row => Equals(row[4], "shared"))).ShouldNotBeNull()[2].ShouldBe(t);
        await GraphStatements.RunAsync(session, "DROP CONSTRAINT shared");
        await GraphStatements.RunAsync(session, "CREATE INDEX shared FOR (n:B) ON (n.q)");
        ((await GraphStatements.RowsAsync(session, "SHOW INDEXES")).SingleOrDefault(row => Equals(row[3], "shared"))).ShouldNotBeNull()[1].ShouldBe(b);
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldHaveSingleItem();
        await GraphStatements.RunAsync(session, "DROP INDEX shared");
        var missing = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "DROP INDEX shared"));
        missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG01021");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Constraints: equivalent and conflicting rules refuse without weakening metadata")]
    public async Task CreateConstraintAsync_ConflictingRules_ShouldRefuseAndRetainRulesAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("constraints", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        await GraphStatements.RunAsync(session, "CREATE LABEL N");
        await GraphStatements.RunAsync(session, "CREATE CONSTRAINT type FOR (n:N) REQUIRE n.p IS :: INT64");

        // Act / Assert
        foreach (var type in new[] { DatabaseType.Int64, DatabaseType.String })
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync($"CREATE CONSTRAINT other FOR (n:N) REQUIRE n.p IS :: {type.ToString().ToUpperInvariant()}"));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03009");
        }
        Guid id = (Guid)(await GraphStatements.RowsAsync(session, "SHOW LABELS")).ShouldHaveSingleItem()[1]!;
        await session.ExecuteAsync("INSERT (:N), (:N {p:NULL})");
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(new(id, "N", DatabaseObjectOwner.Schema, "managed"), context));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, "DROP CONSTRAINT type"));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, "CREATE CONSTRAINT required FOR (n:N) REQUIRE n.p IS NOT NULL"));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema names: a queued creator rechecks global reservations after commit or rollback")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task CreateAsync_QueuedNameCollision_ShouldObserveCommittedReservationAsync(bool rollback, bool firstIndex, bool secondIndex)
    {
        // Arrange: the pending operation and held database lock prove the handoff was exercised.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = GraphDatabaseEngine.Create("names", new());
        var database = await engine.CreateDatabaseAsync("graph", timeout.Token);
        await using var first = await database.CreateSessionAsync(timeout.Token);
        await using var second = await database.CreateSessionAsync(timeout.Token);
        await GraphStatements.RunAsync(first, "CREATE LABEL A", timeout.Token);
        await GraphStatements.RunAsync(first, "CREATE LABEL B", timeout.Token);
        Guid a = (Guid)(await GraphStatements.RowsAsync(first, "SHOW LABELS", timeout.Token)).Single(row => Equals(row[2], "A"))[1]!;
        await using var transaction = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
        // Stage the reservation directly so the other session queues behind an uncommitted name.
        await database.LockWriterAsync(transaction.Context, timeout.Token);
        if (firstIndex)
        {
            await database.Catalog.SaveIndexAsync(new(a, "shared", "p"), transaction.Context, timeout.Token);
            await database.Store.CreateIndexAsync("A", "p", transaction.Context, timeout.Token);
        }
        else { await database.Catalog.CreateConstraintAsync(new(a, "shared", "p"), transaction.Context, timeout.Token); }
        var queued = (secondIndex ? GraphStatements.RunAsync(second, "CREATE INDEX shared FOR (n:B) ON (n.p)", timeout.Token)
            : GraphStatements.RunAsync(second, "CREATE CONSTRAINT shared FOR (n:B) REQUIRE n.p IS NOT NULL", timeout.Token)).AsTask();
        queued.IsCompleted.ShouldBeFalse();

        // Act
        if (rollback) { await transaction.RollbackAsync(timeout.Token); await queued; }
        else
        {
            await transaction.CommitAsync(timeout.Token);
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await queued);
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03008");
        }

        // Assert
        bool expectIndex = rollback ? secondIndex : firstIndex;
        (await GraphStatements.RowsAsync(second, "SHOW INDEXES", timeout.Token)).Count.ShouldBe(expectIndex ? 1 : 0);
        (await GraphStatements.RowsAsync(second, "SHOW CONSTRAINTS", timeout.Token)).Count.ShouldBe(expectIndex ? 0 : 1);
    }
}

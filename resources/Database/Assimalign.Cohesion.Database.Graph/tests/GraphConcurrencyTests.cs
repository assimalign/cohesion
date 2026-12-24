using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsignedValues_ShouldRespectPromotedSchemaTypesAndRetainTheirStoredValue(bool relationship)
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        var properties = new Dictionary<string, object?>
        {
            ["small"] = byte.MaxValue,
            ["medium"] = ushort.MaxValue,
            ["large"] = uint.MaxValue,
            ["largest"] = ulong.MaxValue
        };
        var first = await database.CreateNodeAsync(session, ["Person"], relationship ? null : properties);
        var second = relationship ? await database.CreateNodeAsync(session, ["Person"]) : first;
        if (relationship) { await database.CreateRelationshipAsync(session, first.Id, second.Id, "FRIEND", properties); }
        string target = relationship ? "()-[n:FRIEND]-()" : "(n:Person)";
        foreach (var (key, type) in new[] { ("small", "INT16"), ("medium", "INT32"), ("large", "INT64"), ("largest", "DECIMAL") })
        {
            await session.ExecuteAsync($"CREATE CONSTRAINT type_{key} FOR {target} REQUIRE n.{key} IS :: {type}");
            await session.ExecuteAsync($"CREATE CONSTRAINT required_{key} FOR {target} REQUIRE n.{key} IS NOT NULL");
        }
        IReadOnlyDictionary<string, object?> actual;
        if (relationship)
        {
            actual = (await database.CreateRelationshipAsync(session, first.Id, second.Id, "FRIEND", properties)).Properties;
        }
        else
        {
            var created = await database.CreateNodeAsync(session, ["Person"], properties);
            actual = (await database.GetNodeAsync(session, created.Id)).ShouldNotBeNull().Properties;
        }
        foreach (var item in properties) { actual[item.Key].ShouldBe(item.Value); }
    }

    [Fact]
    public async Task ClosingSessionWhileWaitingForWriter_ShouldAbortAndReleaseALaterGrant()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var blocker = await database.CreateSessionAsync();
        await using var waiting = await database.CreateSessionAsync();
        await using var observer = await database.CreateSessionAsync();
        await database.CreateNodeAsync(blocker, ["Person"]);
        await using var transaction = await blocker.BeginTransactionAsync();
        await database.CreateNodeAsync(blocker, ["Person"]);
        var pending = database.CreateNodeAsync(waiting, ["Person"]).AsTask();
        pending.IsCompleted.ShouldBeFalse();
        await Should.ThrowAsync<DatabaseException>(async () => await database.CreateNodeAsync(waiting, ["Person"]));
        await Should.ThrowAsync<DatabaseException>(async () => await waiting.BeginTransactionAsync());
        await waiting.DisposeAsync();
        waiting.State.ShouldBe(SessionState.Closed);
        await transaction.RollbackAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<DatabaseException>(async () => await pending.WaitAsync(timeout.Token));
        var next = await database.CreateNodeAsync(observer, ["Person"], cancellationToken: timeout.Token);
        (await database.GetNodeAsync(observer, next.Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task CancellingWriterWait_ShouldReleaseSessionAndLeaveOtherTransactionsUsable()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var blocker = await database.CreateSessionAsync();
        await using var waiting = await database.CreateSessionAsync();
        await database.CreateNodeAsync(blocker, ["Person"]);
        await using var transaction = await blocker.BeginTransactionAsync();
        await database.CreateNodeAsync(blocker, ["Person"]);
        using var cancellation = new CancellationTokenSource();
        var pending = database.CreateNodeAsync(waiting, ["Person"], cancellationToken: cancellation.Token).AsTask();
        pending.IsCompleted.ShouldBeFalse();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await pending);
        await transaction.CommitAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await database.CreateNodeAsync(waiting, ["Person"], cancellationToken: timeout.Token)).Id.Value.ShouldBeGreaterThan(0UL);
    }

    [Fact]
    public async Task StaleSnapshot_ShouldRejectNodeWriteAfterPropertyConstraintChanged()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var stale = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await writer.ExecuteAsync("CREATE LABEL Person");
        await using var transaction = await stale.BeginTransactionAsync();
        await writer.ExecuteAsync("CREATE CONSTRAINT property_type FOR (n:Person) REQUIRE n.age IS :: INT64");
        await writer.ExecuteAsync("CREATE CONSTRAINT property_required FOR (n:Person) REQUIRE n.age IS NOT NULL");
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await database.CreateNodeAsync(stale, ["Person"]));
        // The engine aborted the explicit transaction: it stays Faulted and refuses work until the caller rolls back (#1188).
        transaction.State.ShouldBe(TransactionState.Faulted);
        (await Should.ThrowAsync<DatabaseException>(async () => await database.CreateNodeAsync(stale, ["Person"])))
            .InnerException.ShouldBeSameAs(conflict);
        await transaction.RollbackAsync();
        transaction.State.ShouldBe(TransactionState.RolledBack);
        (await database.CreateNodeAsync(writer, ["Person"], new Dictionary<string, object?> { ["age"] = 42L })).Properties["age"].ShouldBe(42L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Snapshot write: a property key that another session added does not abort it")]
    [InlineData("INSERT (:Person {age: 42})", "INSERT (:Person)")]
    [InlineData("INSERT (:Person {age: 42})", "INSERT (:Person {name: 'Ada'})")]
    [InlineData("CREATE INDEX by_age FOR (n:Person) ON (n.age)", "MATCH (n:Person) SET n.name = 'Ada'")]
    public async Task StaleSnapshot_ShouldWriteAfterAnotherSessionAddedAPropertyKey(string addition, string write)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var stale = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await writer.ExecuteAsync("INSERT (:Person)");
        await using var transaction = await stale.BeginTransactionAsync();
        await writer.ExecuteAsync(addition);

        // Act
        await stale.ExecuteAsync(write);
        await transaction.CommitAsync();

        // Assert
        transaction.State.ShouldBe(TransactionState.Committed);
        (await GraphStatements.RowsAsync(writer, "SHOW PROPERTY KEYS")).ShouldContain(row => Equals(row[4], "age"));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Snapshot write: adding the property key that another session added is a write conflict")]
    public async Task StaleSnapshot_ShouldRejectThePropertyKeyThatAnotherSessionAdded()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var stale = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await writer.ExecuteAsync("INSERT (:Person)");
        await using var transaction = await stale.BeginTransactionAsync();
        await writer.ExecuteAsync("INSERT (:Person {age: 42})");

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await stale.ExecuteAsync("INSERT (:Person {age: 43})"));

        // Assert
        conflict.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04007");
        transaction.State.ShouldBe(TransactionState.Faulted);
        await transaction.RollbackAsync();
        (await GraphStatements.RowsAsync(writer, "MATCH (n:Person) RETURN n.age")).Select(row => row[0]).ShouldBe([null, 42L], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleDrop_ShouldRefuseNewlyCommittedGraphData(bool relationship)
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var stale = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await GraphStatements.RunAsync(writer, "CREATE LABEL Person");
        await GraphStatements.RunAsync(writer, "CREATE RELATIONSHIP TYPE FRIEND");
        await using var transaction = await stale.BeginTransactionAsync();
        var first = await database.CreateNodeAsync(writer, ["Person"]);
        if (relationship)
        {
            var second = await database.CreateNodeAsync(writer, ["Person"]);
            await database.CreateRelationshipAsync(writer, first.Id, second.Id, "FRIEND");
        }
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (relationship) { await GraphStatements.RunAsync(stale, "DROP RELATIONSHIP TYPE FRIEND"); }
            else { await GraphStatements.RunAsync(stale, "DROP LABEL Person"); }
        });
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04025");
        transaction.State.ShouldBe(TransactionState.Faulted);
        await transaction.RollbackAsync();
        transaction.State.ShouldBe(TransactionState.RolledBack);
        var inUse = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (relationship) { await GraphStatements.RunAsync(stale, "DROP RELATIONSHIP TYPE FRIEND"); }
            else { await GraphStatements.RunAsync(stale, "DROP LABEL Person"); }
        });
        inUse.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        (await GraphStatements.RowsAsync(writer, "SHOW LABELS")).ShouldHaveSingleItem()[2].ShouldBe("Person");
        (await GraphStatements.RowsAsync(writer, "SHOW RELATIONSHIP TYPES")).ShouldHaveSingleItem()[2].ShouldBe("FRIEND");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PropertyConstraintChange_ShouldValidateExistingNodesAndRelationships(bool relationship)
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        var first = await database.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["age"] = "unknown" });
        var second = await database.CreateNodeAsync(session, ["Person"]);
        if (relationship)
        {
            await database.CreateRelationshipAsync(session, first.Id, second.Id, "FRIEND", new Dictionary<string, object?> { ["age"] = "unknown" });
        }
        string target = relationship ? "()-[n:FRIEND]-()" : "(n:Person)";
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"CREATE CONSTRAINT typed FOR {target} REQUIRE n.age IS :: INT64"));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        error.Message.ShouldNotContain("CG03010:");
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS"))
            .Single(row => Equals(row[3], relationship ? "FRIEND" : "Person"))[5].ShouldBeNull();
        (await database.GetNodeAsync(session, first.Id)).ShouldNotBeNull().Properties["age"].ShouldBe("unknown");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Composition: writer locking precedes every stage and empty writes retain the lock")]
    public async Task Execute_LinearWrite_ShouldLockBeforeFirstStageAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("linear-lock", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        int blockedErrors = 0, blockedWriters = 0;
        var elapsed = Stopwatch.StartNew();
        // Act: exercise both lock edges for at least 250 ms and at least two complete rounds.
        do
        {
            await using (var transaction = await first.BeginTransactionAsync(token))
            {
                await first.ExecuteAsync("INSERT (:Holding)", cancellationToken: token);
                var pending = second.ExecuteAsync("LET x = 1 / 0 INSERT (:NeverWritten)", cancellationToken: token).AsTask();
                await Task.WhenAny(pending, Task.Delay(10, token));
                bool blockedBeforeExpression = !pending.IsCompleted;
                await transaction.RollbackAsync(token);
                var error = await Should.ThrowAsync<DatabaseException>(async () => await pending);
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02013");
                blockedBeforeExpression.ShouldBeTrue("a write statement must wait before evaluating its first LET");
                blockedErrors++;
            }
            await using (var transaction = await first.BeginTransactionAsync(token))
            {
                await first.ExecuteAsync("FILTER FALSE INSERT (:NeverWritten)", cancellationToken: token);
                var pending = second.ExecuteAsync("INSERT (:Other)", cancellationToken: token).AsTask();
                await Task.WhenAny(pending, Task.Delay(10, token));
                bool blockedBehindEmptyWrite = !pending.IsCompleted;
                await transaction.CommitAsync(token);
                (await pending).AffectedCount.ShouldBe(1);
                blockedBehindEmptyWrite.ShouldBeTrue("an empty write pipeline must already hold its writer lock");
                blockedWriters++;
            }
        } while ((elapsed.Elapsed < TimeSpan.FromMilliseconds(250) || blockedErrors < 2 || blockedWriters < 2) && elapsed.Elapsed < TimeSpan.FromSeconds(10));
        // Assert
        blockedErrors.ShouldBeGreaterThanOrEqualTo(2);
        blockedWriters.ShouldBe(blockedErrors);
    }
}

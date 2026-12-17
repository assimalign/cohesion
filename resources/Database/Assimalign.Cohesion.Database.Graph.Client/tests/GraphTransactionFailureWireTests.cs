using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

/// <summary>
/// A failed statement inside an explicit transaction aborts it over the wire exactly as in process
/// (#1188). The graph wire protocol has no transaction control yet (Graph DESIGN, "Transactions,
/// atomicity and recovery"), so each test opens the explicit transaction on the server session's
/// engine session, the scope every wire statement of that connection executes in.
/// </summary>
public sealed class GraphTransactionFailureWireTests
{
    /// <summary>A failure, then a DETACH DELETE, then ROLLBACK leaves the graph unchanged and the session reusable.</summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - A failed statement aborts the explicit transaction and later statements are refused")]
    public async Task QueryAsync_FailureInsideExplicitTransaction_ShouldRefuseLaterStatementsUntilRollback()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        (await connection.ExecuteAsync("INSERT (:Keep {name: 'k'})-[:LINK]->(:Keep {name: 'j'})", cancellationToken: harness.Token)).ShouldBe(3);
        var serverSession = harness.Server.Sessions.ShouldHaveSingleItem();
        var transaction = await serverSession.DatabaseSession.ShouldNotBeNull().BeginTransactionAsync(harness.Token);
        (await connection.ExecuteAsync("INSERT (:Pending {name: 'p'})", cancellationToken: harness.Token)).ShouldBe(1);

        // Act
        var failure = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.QueryAsync("MATCH (n) RETURN m.name", cancellationToken: harness.Token));
        var refused = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.ExecuteAsync("MATCH (n) DETACH DELETE n", cancellationToken: harness.Token));
        var refusedRead = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token));
        var faultedState = transaction.State;
        await transaction.RollbackAsync(harness.Token);

        // Assert
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.Diagnostics.ShouldContain(item => item.Code == "CG05001");
        failure.Message.ShouldNotContain("CG05001:", Case.Sensitive);
        refused.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        refused.Diagnostics.ShouldContain(item => item.Code == "CG04007");
        refused.Message.ShouldNotContain("CG04007:", Case.Sensitive);
        refusedRead.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        refusedRead.Diagnostics.ShouldContain(item => item.Code == "CG04007");
        refusedRead.Message.ShouldNotContain("CG04007:", Case.Sensitive);
        faultedState.ShouldBe(TransactionState.Faulted);
        connection.IsOpen.ShouldBeTrue();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(serverSession.Id);
        (await connection.QueryAsync("MATCH (n:Keep) RETURN n.name", cancellationToken: harness.Token))
            .Select(row => (string?)row[0]).Order().ShouldBe(["j", "k"]);
        (await connection.QueryAsync("MATCH (a:Keep)-[r:LINK]->(b:Keep) RETURN a.name", cancellationToken: harness.Token)).ShouldHaveSingleItem();
        (await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token)).Select(row => (string?)row[2]).ShouldBe(["Keep"]);
    }

    /// <summary>
    /// A read of an unknown label or relationship type is not a failed statement (#1228): over
    /// protocol 1.0, which has no frame for its warning, the client sees an empty result, and the
    /// explicit transaction stays active, so its earlier write commits. A write whose MATCH names
    /// an unknown label matches nothing and fails nothing either.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - A read of an unknown label is empty and keeps the explicit transaction")]
    public async Task QueryAsync_UnknownTokenReadInsideExplicitTransaction_ShouldReturnEmptyAndKeepTransaction()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        (await connection.ExecuteAsync("INSERT (:Keep {name: 'k'})-[:LINK]->(:Keep {name: 'j'})", cancellationToken: harness.Token)).ShouldBe(3);
        var serverSession = harness.Server.Sessions.ShouldHaveSingleItem();
        var transaction = await serverSession.DatabaseSession.ShouldNotBeNull().BeginTransactionAsync(harness.Token);
        (await connection.ExecuteAsync("INSERT (:Pending {name: 'p'})", cancellationToken: harness.Token)).ShouldBe(1);

        // Act
        var labelRead = await connection.QueryAsync("MATCH (n:Missing) RETURN n.name", cancellationToken: harness.Token);
        var typeRead = await connection.QueryAsync("MATCH (a:Keep)-[r:Missing]->(b) RETURN r.name", cancellationToken: harness.Token);
        var paths = new List<GraphPath>();
        await foreach (var path in connection.QueryPathsAsync("MATCH (n:Missing) RETURN n", cancellationToken: harness.Token)) { paths.Add(path); }
        long deleted = await connection.ExecuteAsync("MATCH (n:Missing) DETACH DELETE n", cancellationToken: harness.Token);
        var state = transaction.State;
        await transaction.CommitAsync(harness.Token);

        // Assert
        labelRead.ShouldBeEmpty();
        labelRead.Columns.ShouldHaveSingleItem().Name.ShouldBe("n.name");
        labelRead.AffectedCount.ShouldBe(-1);
        typeRead.ShouldBeEmpty();
        paths.ShouldBeEmpty();
        deleted.ShouldBe(0);
        state.ShouldBe(TransactionState.Active);
        transaction.State.ShouldBe(TransactionState.Committed);
        connection.IsOpen.ShouldBeTrue();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(serverSession.Id);
        (await connection.QueryAsync("MATCH (n:Pending) RETURN n.name", cancellationToken: harness.Token))
            .Select(row => (string?)row[0]).ShouldBe(["p"]);
    }

    /// <summary>A wire statement rejected while parsing or validating its request aborts the transaction as well.</summary>
    /// <param name="statement">The statement the server rejects before execution.</param>
    /// <param name="code">The error code the rejection reports.</param>
    /// <param name="fragment">A fragment of the rejection's message, which the later refusal repeats as its cause.</param>
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - Parse and request-validation failures abort the explicit transaction")]
    [InlineData("MATCH (n RETURN n.name", ProtocolErrorCode.ParseFailure, "Expected ')'.")]
    [InlineData("MATCH (n:Keep) RETURN n", ProtocolErrorCode.ExecutionFailure, "ExecutePaths")]
    public async Task QueryAsync_RejectedStatementInsideExplicitTransaction_ShouldAbortTransaction(string statement, ProtocolErrorCode code, string fragment)
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var serverSession = harness.Server.Sessions.ShouldHaveSingleItem();
        var transaction = await serverSession.DatabaseSession.ShouldNotBeNull().BeginTransactionAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:Pending {name: 'p'})", cancellationToken: harness.Token);

        // Act
        var failure = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.QueryAsync(statement, cancellationToken: harness.Token));
        var refused = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.ExecuteAsync("INSERT (:Late)", cancellationToken: harness.Token));
        var faultedState = transaction.State;
        await transaction.RollbackAsync(harness.Token);

        // Assert
        failure.Code.ShouldBe(code);
        failure.Message.ShouldContain(fragment, Case.Sensitive);
        refused.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        refused.Diagnostics.ShouldContain(item => item.Code == "CG04007");
        refused.Message.ShouldNotContain("CG04007:", Case.Sensitive);
        refused.Message.ShouldContain(fragment, Case.Sensitive);
        var cause = failure.Diagnostics.ShouldHaveSingleItem();
        refused.Diagnostics[0].Code.ShouldBe("CG04007");
        refused.Diagnostics[1].Code.ShouldBe(cause.Code);
        refused.Diagnostics[1].Message.ShouldBe(cause.Message);
        refused.Diagnostics[1].Start.ShouldBeNull();
        refused.Diagnostics[1].End.ShouldBeNull();
        refused.Message.ShouldNotContain(cause.Code + ":", Case.Sensitive);
        faultedState.ShouldBe(TransactionState.Faulted);
        connection.IsOpen.ShouldBeTrue();
        (await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token)).ShouldBeEmpty();
    }

    /// <summary>A statement whose result the server cannot encode fails for the client, so it aborts the transaction too.</summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - A result the server cannot encode aborts the explicit transaction")]
    public async Task QueryAsync_ResultEncodingFailsInsideExplicitTransaction_ShouldAbortTransaction()
    {
        // Arrange: a conditional expression constructs a value beyond the codec depth bound.
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using (var typed = await harness.Database.CreateSessionAsync(harness.Token))
        {
            await harness.Database.CreateNodeAsync(typed, ["Unsigned"], new Dictionary<string, object?> { ["p"] = 7u }, harness.Token);
        }
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var serverSession = harness.Server.Sessions.ShouldHaveSingleItem();
        var transaction = await serverSession.DatabaseSession.ShouldNotBeNull().BeginTransactionAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:Pending)", cancellationToken: harness.Token);

        // Act
        var failure = await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.QueryAsync("RETURN " + new string('[', GraphValueCodec.MaxDepth + 1) + "1" + new string(']', GraphValueCodec.MaxDepth + 1), cancellationToken: harness.Token));
        var faultedState = transaction.State;
        var commitError = await Should.ThrowAsync<DatabaseException>(async () => await transaction.CommitAsync(harness.Token));

        // Assert
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.Message.ShouldContain("depth 64", Case.Sensitive);
        faultedState.ShouldBe(TransactionState.Faulted);
        commitError.Diagnostics[0].Code.ShouldBe("CG04007");
        commitError.Message.ShouldContain("depth 64", Case.Sensitive);
        transaction.State.ShouldBe(TransactionState.RolledBack);
        connection.IsOpen.ShouldBeTrue();
        (await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token)).ShouldHaveSingleItem()[2].ShouldBe("Unsigned");
        await using var observer = await harness.Database.CreateSessionAsync(harness.Token);
        var labels = new List<string?>();
        var result = (DatabaseResultSet)await observer.ExecuteAsync("SHOW LABELS", cancellationToken: harness.Token);
        await using (result)
        {
            await foreach (var row in result.GetRowsAsync(harness.Token)) { labels.Add(row.GetString(2)); }
        }
        labels.ShouldBe(["Unsigned"]);
    }

    /// <summary>COMMIT of a transaction a wire statement aborted commits nothing; the session returns to autocommit.</summary>
    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Commit after a failed wire statement commits nothing")]
    public async Task CommitAsync_AfterFailedWireStatement_ShouldCommitNothing()
    {
        // Arrange
        await using var harness = await GraphClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        var serverSession = harness.Server.Sessions.ShouldHaveSingleItem();
        var transaction = await serverSession.DatabaseSession.ShouldNotBeNull().BeginTransactionAsync(harness.Token);
        await connection.ExecuteAsync("INSERT (:Pending {name: 'p'})", cancellationToken: harness.Token);
        await Should.ThrowAsync<GraphClientException>(async () =>
            await connection.QueryAsync("MATCH (n) RETURN m.name", cancellationToken: harness.Token));

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await transaction.CommitAsync(harness.Token));
        (await connection.ExecuteAsync("INSERT (:After)", cancellationToken: harness.Token)).ShouldBe(1);

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CG04007");
        transaction.State.ShouldBe(TransactionState.RolledBack);
        (await connection.QueryAsync("SHOW LABELS", cancellationToken: harness.Token)).Select(row => (string?)row[2]).ShouldBe(["After"]);
    }
}

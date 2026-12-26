using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// A rollback takes back the nodes and edges that a transaction wrote before the transaction has ended, and so does
/// the close of the database. A statement that still runs then finds fewer of them, or a part of one. It reports the
/// end, and never returns what it found or an error about damaged data.
/// </summary>
public sealed class GraphResultAfterEndTests
{
    private static readonly (string Name, string Gql, int Nodes, int Size, long Whole)[] _statements =
    [
        ("rows", "MATCH (n:P) RETURN hold(n.k) AS k", 1000, 10, 1000),
        ("sorted", "MATCH (n:P) RETURN hold(n.k) AS k ORDER BY k DESC", 1000, 10, 1000),
        ("count", "MATCH (n:P) WHERE hold(n.k) >= 0 RETURN COUNT(*) AS c", 1000, 10, 1000),
        ("edges", "MATCH (a:P)-[:R]->(b:P) WHERE hold(a.k) >= 0 RETURN b.k", 200, 10, 199),
        ("large", "MATCH (n:P) RETURN hold(n.k) AS k, n.t", 100, 7000, 100),
        ("update", "MATCH (n:P) WHERE hold(n.k) = 999 SET n.g = 1", 1000, 10, 1),
        ("delete", "MATCH (n:P) WHERE hold(n.k) = 999 DETACH DELETE n", 1000, 10, 1),
    ];

    /// <summary>
    /// Every statement with a rollback that has not finished, and four of them with every other end.
    /// </summary>
    public static IEnumerable<object[]> Cases()
    {
        foreach (var statement in _statements) { yield return [statement.Name, "rollback", "CK04002"]; }
        yield return ["rows", "rolled back", "CK04002"];
        foreach (string statement in new[] { "rows", "count", "large", "update" })
        {
            yield return [statement, "session", "CK07004"];
            yield return [statement, "close", "CG09019"];
            yield return [statement, "drop", "CG09019"];
        }
    }

    /// <summary>
    /// The transaction ends between two nodes of a statement, and its other nodes are gone before the statement goes on.
    /// </summary>
    /// <param name="statement">The statement.</param>
    /// <param name="end">
    /// How the transaction ends: "rollback", a rollback that has taken back the nodes and has not finished; "close" and "drop",
    /// the same with the disposal and with the drop of the database; "rolled back" and "session", a finished rollback, and a finished
    /// disposal of the session.
    /// </param>
    /// <param name="code">The code of the error.</param>
    [Theory(DisplayName = "Cohesion Test [Graph] - Session: a statement whose transaction ends meanwhile reports the end")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_TransactionEndsBetweenTwoNodes_ShouldReportTheEndAsync(string statement, string end, string code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (_, gql, nodes, size, whole) = _statements.Single(candidate => candidate.Name == statement);
        Action row = () => { };
        var builder = GraphDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("hold", value => { row(); return value; }));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        using var held = new HeldEnd(database.Coordinator, transaction.Context, releaseOnError: true);
        await session.ExecuteAsync("FOR k IN $list INSERT (:P {k: k, t: $t})", new Dictionary<string, object?>
        {
            ["list"] = Enumerable.Range(0, nodes).Select(index => (object?)(long)index).ToList(),
            ["t"] = new string('x', size),
        }, timeout.Token);
        if (statement == "edges")
        {
            await session.ExecuteAsync("MATCH (a:P), (b:P) WHERE b.k = a.k + 1 INSERT (a)-[:R]->(b)", cancellationToken: timeout.Token);
        }
        if (statement != "delete") { (await CountAsync(session, gql, statement == "count", timeout.Token)).ShouldBe(whole); }
        row = held.Row;
        held.Arm(() => end switch
        {
            "session" => session.DisposeAsync(),
            "close" => database.DisposeAsync(),
            "drop" => engine.DropDatabaseAsync("app", timeout.Token),
            _ => transaction.RollbackAsync(timeout.Token),
        }, finish: end is "rolled back" or "session");

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(gql, cancellationToken: timeout.Token));

        // Assert
        held.Failure.ShouldBeNull();
        held.Reached.ShouldBeTrue();
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        await held.FinishAsync();
        if (end is "rollback" or "rolled back")
        {
            (await CountAsync(session, "MATCH (n:P) RETURN COUNT(*) AS c", scalar: true, timeout.Token)).ShouldBe(0);
        }
    }

    /// <summary>
    /// A statement fails after its transaction was rolled back, or, outside a transaction, after its session or its database was closed.
    /// </summary>
    /// <param name="end">"rollback", "session" or "close", the disposal of the session or of the database.</param>
    /// <param name="damage">Whether the statement's own failure is a report of damage, which other code would search for and report.</param>
    [Theory(DisplayName = "Cohesion Test [Graph] - Session: a statement that fails after the end of its transaction, session or database reports the end")]
    [InlineData("rollback", false)]
    [InlineData("rollback", true)]
    [InlineData("session", false)]
    [InlineData("session", true)]
    [InlineData("close", false)]
    public async Task ExecuteAsync_FailsAfterTheEnd_ShouldReportTheEndAsync(string end, bool damage)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Func<ValueTask> close = () => default;
        var builder = GraphDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("fail", _ =>
        {
            close().AsTask().GetAwaiter().GetResult();
            throw damage ? new StorageCorruptionException("Own failure.") : new InvalidOperationException("Own failure.");
        }));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("INSERT (:P {k: 1})", cancellationToken: timeout.Token);
        await using var transaction = end == "rollback" ? await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token) : null;
        close = () => end switch
        {
            "rollback" => transaction!.RollbackAsync(timeout.Token),
            "session" => session.DisposeAsync(),
            _ => database.DisposeAsync(),
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync("MATCH (n:P) RETURN fail(n.k) AS k", cancellationToken: timeout.Token));

        // Assert
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(
            end switch { "rollback" => "CK04002", "session" => "CK07004", _ => "CG09019" });
        if (end != "close") { (failure!.InnerException is null).ShouldBe(damage); }
    }

    /// <summary>
    /// The caller cancels a statement outside a transaction while the database closes. The close has already ended the statement's
    /// own transaction, and the statement still reports the cancellation.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Session: a statement that its caller cancels while the database closes reports the cancellation")]
    public async Task ExecuteAsync_CancelledWhileTheDatabaseCloses_ShouldReportTheCancellationAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var caller = new CancellationTokenSource();
        Action row = () => { };
        var builder = GraphDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("stop", value => { if (value == 1) { row(); } return value; }));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("FOR k IN $list INSERT (:P {k: k})", new Dictionary<string, object?>
        {
            ["list"] = Enumerable.Range(0, 1000).Select(index => (object?)(long)index).ToList(),
        }, timeout.Token);
        row = () =>
        {
            database.DisposeAsync().AsTask().Wait(timeout.Token);
            caller.Cancel();
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync("MATCH (n:P) RETURN stop(n.k) AS k", cancellationToken: caller.Token));

        // Assert
        failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
    }

    private static async Task<long> CountAsync(GraphDatabaseSession session, string gql, bool scalar, CancellationToken cancellationToken)
    {
        var result = await session.ExecuteAsync(gql, cancellationToken: cancellationToken);
        if (result is not DatabaseResultSet set) { return result.AffectedCount; }
        await using var _ = set;
        long count = 0;
        await foreach (var row in set.GetRowsAsync(cancellationToken)) { count += scalar ? Convert.ToInt64(row.GetValue(0)) : 1; }
        return count;
    }
}

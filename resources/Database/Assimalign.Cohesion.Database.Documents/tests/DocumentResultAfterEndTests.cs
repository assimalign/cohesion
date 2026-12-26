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

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A rollback takes back the documents that a transaction wrote before the transaction has ended, and so does the
/// close of the database. A statement that still runs then finds fewer documents, or a part of one. It reports the
/// end, and never returns what it found or an error about the documents.
/// </summary>
public sealed class DocumentResultAfterEndTests
{
    private static readonly (string Name, string Sql, int Documents, int Size, long Whole)[] _statements =
    [
        ("rows", "SELECT hold(c.v) AS v FROM c", 1000, 10, 1000),
        ("sorted", "SELECT hold(c.v) AS v FROM c ORDER BY c.v DESC", 1000, 10, 1000),
        ("count", "SELECT COUNT(1) AS n FROM c WHERE hold(c.v) >= 0", 1000, 10, 1000),
        ("groups", "SELECT c.g, COUNT(1) AS n FROM c WHERE hold(c.v) >= 0 GROUP BY c.g", 1000, 10, 10),
        ("large", "SELECT hold(c.v) AS v, c.t FROM c", 40, 30_000, 40),
        ("update", "UPDATE c SET g = 1 WHERE hold(c.v) = 999", 1000, 10, 1),
        ("delete", "DELETE FROM c WHERE hold(c.v) = 999", 1000, 10, 1),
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
            yield return [statement, "close", ""];
            yield return [statement, "drop", ""];
        }
    }

    /// <summary>
    /// The transaction ends between two documents of a statement, and its other documents are gone before the statement goes on.
    /// </summary>
    /// <param name="statement">The statement.</param>
    /// <param name="end">
    /// How the transaction ends: "rollback", a rollback that has taken back the documents and has not finished; "close" and "drop",
    /// the same with the disposal and with the drop of the database; "rolled back" and "session", a finished rollback, and a finished
    /// disposal of the session.
    /// </param>
    /// <param name="code">The code of the error, or empty for <see cref="ObjectDisposedException"/>.</param>
    [Theory(DisplayName = "Cohesion Test [Documents] - Session: a statement whose transaction ends meanwhile reports the end")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_TransactionEndsBetweenTwoDocuments_ShouldReportTheEndAsync(string statement, string end, string code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (_, sql, documents, size, whole) = _statements.Single(candidate => candidate.Name == statement);
        Action row = () => { };
        var builder = DocumentDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("hold", value => { row(); return value; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.CreateCollectionAsync("c", timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        using var held = new HeldEnd(database.Coordinator, transaction.Context, releaseOnError: true);
        string text = new('x', size);
        await session.ExecuteAsync("INSERT INTO c (KEY, VALUE) VALUES " + string.Join(',', Enumerable.Range(0, documents)
            .Select(index => $"('k{index:D4}', {{'v':{index}, 'g':{index % 10}, 't':'{text}'}})")), cancellationToken: timeout.Token);
        if (statement != "delete") { (await CountAsync(session, sql, statement == "count", timeout.Token)).ShouldBe(whole); }
        row = held.Row;
        held.Arm(() => end switch
        {
            "session" => session.DisposeAsync(),
            "close" => database.DisposeAsync(),
            "drop" => engine.DropDatabaseAsync("app", timeout.Token),
            _ => transaction.RollbackAsync(timeout.Token),
        }, finish: end is "rolled back" or "session");

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(sql, cancellationToken: timeout.Token));

        // Assert
        held.Failure.ShouldBeNull();
        held.Reached.ShouldBeTrue();
        if (code == "") { failure.ShouldBeOfType<ObjectDisposedException>(); }
        else { failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code); }
        await held.FinishAsync();
        if (end is "rollback" or "rolled back")
        {
            (await CountAsync(session, "SELECT COUNT(1) AS n FROM c", scalar: true, timeout.Token)).ShouldBe(0);
        }
    }

    /// <summary>
    /// A statement fails after its transaction was rolled back, or, outside a transaction, after its session or its database was closed.
    /// </summary>
    /// <param name="end">"rollback", "session" or "close", the disposal of the session or of the database.</param>
    /// <param name="damage">Whether the statement's own failure is a report of damage, which other code would search for and report.</param>
    [Theory(DisplayName = "Cohesion Test [Documents] - Session: a statement that fails after the end of its transaction, session or database reports the end")]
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
        var builder = DocumentDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("fail", _ =>
        {
            close().AsTask().GetAwaiter().GetResult();
            throw damage ? new StorageCorruptionException("Own failure.") : new InvalidOperationException("Own failure.");
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.CreateCollectionAsync("c", timeout.Token);
        await session.ExecuteAsync("INSERT INTO c (KEY, VALUE) VALUES ('k', {'v':1})", cancellationToken: timeout.Token);
        await using var transaction = end == "rollback" ? await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token) : null;
        close = () => end switch
        {
            "rollback" => transaction!.RollbackAsync(timeout.Token),
            "session" => session.DisposeAsync(),
            _ => database.DisposeAsync(),
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync("SELECT fail(c.v) AS v FROM c", cancellationToken: timeout.Token));

        // Assert
        if (end == "close") { failure.ShouldBeOfType<ObjectDisposedException>(); return; }
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(end == "rollback" ? "CK04002" : "CK07004");
        (failure!.InnerException is null).ShouldBe(damage);
    }

    /// <summary>
    /// The caller cancels a statement outside a transaction while the database closes. The close has already ended the statement's
    /// own transaction, and the statement still reports the cancellation.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Documents] - Session: a statement that its caller cancels while the database closes reports the cancellation")]
    public async Task ExecuteAsync_CancelledWhileTheDatabaseCloses_ShouldReportTheCancellationAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var caller = new CancellationTokenSource();
        Action row = () => { };
        var builder = DocumentDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("stop", value => { if (value == 1) { row(); } return value; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.CreateCollectionAsync("c", timeout.Token);
        await session.ExecuteAsync("INSERT INTO c (KEY, VALUE) VALUES " + string.Join(',', Enumerable.Range(0, 1000).Select(index => $"('k{index:D4}', {{'v':{index}}})")),
            cancellationToken: timeout.Token);
        row = () =>
        {
            database.DisposeAsync().AsTask().Wait(timeout.Token);
            caller.Cancel();
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync("SELECT stop(c.v) AS v FROM c", cancellationToken: caller.Token));

        // Assert
        failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
    }

    private static async Task<long> CountAsync(DocumentDatabaseSession session, string sql, bool scalar, CancellationToken cancellationToken)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        if (result is not DatabaseResultSet set) { return result.AffectedCount; }
        await using var _ = set;
        long count = 0;
        await foreach (var row in set.GetRowsAsync(cancellationToken)) { count += scalar ? Convert.ToInt64(row.GetValue(0)) : 1; }
        return count;
    }
}

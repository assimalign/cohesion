using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using static KeyValueTestHarness;

/// <summary>
/// A rollback takes back the entries that a transaction wrote before the transaction has ended, and so does the
/// close of the database. A command that still runs then finds fewer entries. It reports the end, as a command
/// that meets the end when it starts does, and never returns what it found.
/// </summary>
public sealed class KeyValueResultAfterEndTests
{
    private const int entries = 500;

    // The number is the entry before which the transaction ends.
    private static readonly (string Name, KeyValueRequest Request, int Entry)[] _commands =
    [
        ("scan", new KeyValueScanRequest(), 2),
        ("get", new KeyValueGetRequest(Key(1)), 1),
        ("exists", new KeyValueExistsRequest(Key(1)), 1),
        ("delete", new KeyValueDeleteRequest(Key(1)), 1),
        ("writes", new KeyValueWriteRequest(
        [
            new KeyValuePutRequest(Key(1), Bytes("new"), new() { OnlyIfAbsent = true }),
            new KeyValueDeleteRequest(Key(2)),
        ]), 2),
    ];

    /// <summary>
    /// Every command with a rollback that has not finished, and two of them with every other end.
    /// </summary>
    public static IEnumerable<object[]> Cases()
    {
        foreach (var command in _commands) { yield return [command.Name, "rollback", "CK04006"]; }
        yield return ["scan", "rolled back", "CK04005"];
        foreach (string command in new[] { "scan", "get" })
        {
            yield return [command, "session", "CV04101"];
            yield return [command, "close", "CV04101"];
            yield return [command, "drop", "CV04101"];
        }
    }

    /// <summary>
    /// The transaction ends between two entries of a command, and its other entries are gone before the command goes on.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="end">
    /// How the transaction ends: "rollback", a rollback that has taken back the entries and has not finished; "session", "close" and
    /// "drop", the same with the disposal of the session, and of the database, and with the drop of the database; "rolled back", a
    /// finished rollback.
    /// </param>
    /// <param name="code">The code of the error.</param>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Session: a command whose transaction ends meanwhile reports the end")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_TransactionEndsBetweenTwoEntries_ShouldReportTheEndAsync(string command, string end, string code)
    {
        // Arrange
        var (_, request, entry) = _commands.Single(candidate => candidate.Name == command);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = KeyValueDatabaseEngine.Create("ends", new());
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        using var held = new HeldEnd(database.Coordinator, transaction.Context);
        await session.ExecuteAsync(new KeyValueWriteRequest([.. Enumerable.Range(0, entries).Select(index => new KeyValuePutRequest(Key(index), Bytes("value")))]),
            timeout.Token);
        (await CountAsync(session, timeout.Token)).ShouldBe(entries);
        database.DataStorage.EntryReading = held.Row;
        held.Arm(() => end switch
        {
            "session" => session.DisposeAsync(),
            "close" => database.DisposeAsync(),
            "drop" => engine.DropDatabaseAsync("app", timeout.Token),
            _ => transaction.RollbackAsync(timeout.Token),
        }, entry, finish: end == "rolled back");

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(request, timeout.Token));

        // Assert
        held.Failure.ShouldBeNull();
        held.Reached.ShouldBeTrue();
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        DatabaseFailure.Walk(failure!).Where(error => error.Message == failure!.Message).ShouldHaveSingleItem();
        await held.FinishAsync();
        if (end is "rollback" or "rolled back") { (await CountAsync(session, timeout.Token)).ShouldBe(0); }
    }

    /// <summary>
    /// The caller cancels a command outside a transaction while the database closes. The close has already ended the command's
    /// own transaction, and the command still reports the cancellation.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Session: a command that its caller cancels while the database closes reports the cancellation")]
    public async Task ExecuteAsync_CancelledWhileTheDatabaseCloses_ShouldReportTheCancellationAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var caller = new CancellationTokenSource();
        KeyValueDatabase? database = null;
        var builder = KeyValueDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(KeyValueFunction.Create<long, long>("stop", value =>
        {
            database!.DisposeAsync().AsTask().Wait(timeout.Token);
            caller.Cancel();
            caller.Token.ThrowIfCancellationRequested();
            return value;
        }));
        await using var engine = builder.Build();
        database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(new KeyValueFunctionRequest("stop", [1L]), caller.Token));

        // Assert
        failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
    }

    private static ReadOnlyMemory<byte> Key(int index) => Bytes($"k{index:D4}");

    private static async Task<int> CountAsync(KeyValueDatabaseSession session, CancellationToken cancellationToken)
    {
        await using var rows = (await session.ExecuteAsync(new KeyValueScanRequest(), cancellationToken)).ShouldBeAssignableTo<DatabaseResultSet>()!;
        int count = 0;
        await foreach (var _ in rows.GetRowsAsync(cancellationToken)) { count++; }
        return count;
    }
}

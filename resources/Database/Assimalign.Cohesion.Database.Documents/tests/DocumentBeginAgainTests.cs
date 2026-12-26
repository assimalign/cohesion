using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A statement outside an explicit transaction, or at READ COMMITTED, begins again once when another transaction
/// changed what it writes. Its caller sees what the statement would have done a moment later, never the conflict.
/// The refusal that stays in a transaction at SNAPSHOT is in <see cref="DocumentWriteConflictTests"/>.
/// </summary>
public sealed class DocumentBeginAgainTests
{
    private static readonly (string Statement, string Change, long Affected, string Expected)[] _changes =
    [
        ("UPDATE items SET n = add(n) WHERE META().id = 'd2'", "UPDATE items SET n = 10 WHERE META().id = 'd2'", 1, "0,1,11,3,4"),
        ("UPDATE items SET n = add(n)", "UPDATE items SET n = 10 WHERE META().id = 'd4'", 5, "1,2,3,4,11"),
        ("UPDATE items SET n = add(n)", "DELETE FROM items WHERE META().id = 'd4'", 4, "1,2,3,4"),
        ("UPDATE items SET n = add(n) WHERE n >= 0", "UPDATE items SET n = -5 WHERE META().id = 'd4'", 4, "1,2,3,4,-5"),
        ("DELETE FROM items WHERE add(n) > 3", "UPDATE items SET n = 0 WHERE META().id = 'd4'", 1, "0,1,2,0"),
        ("UPSERT INTO items (KEY k, VALUE v) SELECT 'd2' AS k, {'n':add(s)} AS v FROM [20] AS s", "DELETE FROM items WHERE META().id = 'd2'", 1, "0,1,21,3,4"),
        ("MERGE INTO items t USING ['d0','d1','d4','d5'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = add(t.n) WHEN NOT MATCHED THEN INSERT {'n':7}",
            "DELETE FROM items WHERE META().id = 'd4'", 4, "1,2,2,3,7,7"),
    ];

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should lose no update of 8 clients that add 1 to one counter")]
    public async Task ExecuteAsync_ManyClientsAddOne_ShouldLoseNoUpdateAsync()
    {
        // Arrange
        const int clients = 8, updates = 40;
        await using var test = await StartAsync("{'n':0}");
        var sessions = new List<DocumentDatabaseSession>();
        for (int client = 0; client < clients; client++) { sessions.Add(await test.Database.CreateSessionAsync(test.Token)); }

        // Act
        await Task.WhenAll(sessions.Select(session => Task.Run(async () =>
        {
            for (int update = 0; update < updates; update++)
            {
                (await session.ExecuteAsync("UPDATE items SET n = n + 1 WHERE META().id = 'd0'", cancellationToken: test.Token)).AffectedCount.ShouldBe(1);
            }
        }, test.Token)));

        // Assert
        (await test.ValuesAsync("SELECT RAW n FROM items")).ShouldBe([(decimal)(clients * updates)]);
        foreach (var session in sessions) { await session.DisposeAsync(); }
    }

    /// <summary>
    /// Every statement alone and in a transaction at READ COMMITTED.
    /// </summary>
    public static IEnumerable<object[]> Changes()
    {
        foreach (var (statement, change, affected, expected) in _changes)
        {
            yield return [statement, change, false, affected, expected];
            yield return [statement, change, true, affected, expected];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Begin again: Should do what the statement would do a moment later")]
    [MemberData(nameof(Changes))]
    public async Task ExecuteAsync_ChangedMeanwhile_ShouldSeeTheChangeAsync(string statement, string change, bool readCommitted, long affected, string expected)
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}", "{'n':1}", "{'n':2}", "{'n':3}", "{'n':4}");
        await test.ExecuteAsync("CREATE INDEX ix ON items (n)");
        test.ChangeOnce(change);
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;

        // Act
        var result = await test.Session.ExecuteAsync(statement, cancellationToken: test.Token);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert
        result.AffectedCount.ShouldBe(affected);
        test.Changes.ShouldBe(1);
        var values = expected.Split(',').Select(value => (object?)decimal.Parse(value)).ToArray();
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe(values);
        // The index holds the values of the second run only.
        (await test.ValuesAsync("SELECT RAW n FROM items WHERE n >= -100 ORDER BY n")).ShouldBe(values.Order().ToArray());
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Begin again: Should take a unique value that another transaction freed")]
    [InlineData("INSERT INTO items (KEY k, VALUE v) SELECT 'd9' AS k, {'n':add(s)} AS v FROM [1] AS s", false, "0,1,2")]
    [InlineData("INSERT INTO items (KEY k, VALUE v) SELECT 'd9' AS k, {'n':add(s)} AS v FROM [1] AS s", true, "0,1,2")]
    [InlineData("UPDATE items SET n = add(n) WHERE META().id = 'd1'", false, "0,2")]
    [InlineData("UPDATE items SET n = add(n) WHERE META().id = 'd1'", true, "0,2")]
    public async Task ExecuteAsync_UniqueValueFreedMeanwhile_ShouldTakeItAsync(string statement, bool readCommitted, string expected)
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}", "{'n':1}", "{'n':2}");
        await test.ExecuteAsync("CREATE UNIQUE INDEX ux ON items (n)");
        test.ChangeOnce("DELETE FROM items WHERE META().id = 'd2'");
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;

        // Act
        var result = await test.Session.ExecuteAsync(statement, cancellationToken: test.Token);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert
        result.AffectedCount.ShouldBe(1);
        test.Calls.ShouldBe(2);
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe(expected.Split(',').Select(value => (object?)decimal.Parse(value)).ToArray());
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should return each document once, as the second run wrote it")]
    public async Task ExecuteAsync_ReturningChangedMeanwhile_ShouldReturnTheSecondRunAsync()
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}", "{'n':1}", "{'n':2}");
        test.ChangeOnce("UPDATE items SET n = 10 WHERE META().id = 'd2'");

        // Act
        var returned = await test.ValuesAsync("UPDATE items SET n = add(n) RETURNING RAW n");

        // Assert: a function of the application runs in both runs.
        returned.ShouldBe([1m, 2m, 11m]);
        test.Calls.ShouldBe(6);
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe(returned);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should read the list of a subquery again")]
    public async Task ExecuteAsync_ListOfSubqueryChangedMeanwhile_ShouldReadItAgainAsync()
    {
        // Arrange: the first run keeps the list [0,1] in the memory of the statement.
        await using var test = await StartAsync("{'n':0}", "{'n':1}");
        test.ChangeOnce("UPDATE items SET n = 10 WHERE META().id = 'd1'");

        // Act
        var result = await test.Session.ExecuteAsync("UPDATE items SET n = add(n) WHERE n IN (SELECT RAW s.n FROM items s)", cancellationToken: test.Token);

        // Assert
        result.AffectedCount.ShouldBe(2);
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe([1m, 11m]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should refuse a key that another transaction inserted meanwhile as a duplicate")]
    public async Task ExecuteAsync_KeyInsertedMeanwhile_ShouldRefuseTheDuplicateAsync()
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}");
        test.ChangeOnce("INSERT INTO items (KEY, VALUE) VALUES ('d1', {'n':10})");

        // Act
        var failure = await Should.ThrowAsync<DocumentDuplicateKeyException>(async () =>
            await test.ExecuteAsync("INSERT INTO items (KEY k, VALUE v) SELECT s AS k, {'n':add(1)} AS v FROM ['a','d1'] AS s"));

        // Assert: the document before the duplicate is gone too, and the writer lock is free.
        failure.Message.ShouldContain("d1");
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe([0m, 10m]);
        await test.Other.ExecuteAsync("DELETE FROM items", cancellationToken: test.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should not run again after an error that is no conflict")]
    public async Task ExecuteAsync_OtherErrorAfterAChange_ShouldRunOnceAsync()
    {
        // Arrange: the other transaction changes a document that the statement does not write.
        await using var test = await StartAsync("{'n':0}", "{'n':1}");
        test.ChangeOnce("UPDATE items SET n = 10 WHERE META().id = 'd1'");

        // Act
        await Should.ThrowAsync<DocumentDuplicateKeyException>(async () =>
            await test.ExecuteAsync("INSERT INTO items (KEY k, VALUE v) SELECT s AS k, {'n':add(1)} AS v FROM ['a','d0'] AS s"));

        // Assert
        test.Calls.ShouldBe(2);
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe([0m, 10m]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Begin again: Should compare the expected version with the document of the other transaction")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WriteAsync_ChangedWhileItWaits_ShouldCheckTheNewVersionAsync(bool delete, bool expect)
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}");
        var items = await test.Session.GetCollectionAsync("items", test.Token);
        var version = (await items.GetAsync(test.Session, "d0", test.Token)).ShouldNotBeNull().Version;
        await using var writer = await test.Other.BeginTransactionAsync(IsolationLevel.Snapshot, test.Token);
        await test.Other.ExecuteAsync("UPDATE items SET n = 10", cancellationToken: test.Token);
        Task pending = delete ? items.DeleteAsync(test.Session, "d0", expect ? version : null, test.Token).AsTask()
            : items.PutAsync(test.Session, "d0", Encoding.UTF8.GetBytes("{\"n\":20}"), expect ? version : null, test.Token).AsTask();
        pending.IsCompleted.ShouldBeFalse();

        // Act
        await writer.CommitAsync(test.Token);
        var failure = await Record.ExceptionAsync(async () => await pending.WaitAsync(test.Token));

        // Assert
        if (expect) { failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04103"); }
        else { failure.ShouldBeNull(); }
        (await test.ValuesAsync("SELECT RAW n FROM items")).ShouldBe(expect ? [10m] : delete ? [] : [20m]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should begin again in a transaction at READ COMMITTED and keep its savepoints")]
    public async Task ExecuteAsync_ReadCommitted_ShouldKeepTheTransactionAsync()
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}", "{'n':1}", "{'n':2}");
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await test.ExecuteAsync("SAVEPOINT before");
        test.ChangeOnce("UPDATE items SET n = 10 WHERE META().id = 'd2'");

        // Act
        await test.ExecuteAsync("UPDATE items SET n = add(n)");
        var written = await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id");
        await test.ExecuteAsync("ROLLBACK TO SAVEPOINT before");
        var restored = await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id");
        await test.ExecuteAsync("UPDATE items SET n = n + 100");
        await transaction.CommitAsync(test.Token);

        // Assert
        test.Changes.ShouldBe(1);
        written.ShouldBe([1m, 2m, 11m]);
        restored.ShouldBe([0m, 1m, 10m]);
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe([100m, 101m, 110m]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Begin again: Should stop a second run that is canceled and leave nothing of both")]
    public async Task ExecuteAsync_SecondRunCanceled_ShouldLeaveNothingAsync()
    {
        // Arrange
        await using var test = await StartAsync("{'n':0}", "{'n':1}", "{'n':2}");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        test.ChangeOnce("UPDATE items SET n = 10 WHERE META().id = 'd2'");
        test.Called = call => { if (call == 5) { cancellation.Cancel(); } };

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await test.Session.ExecuteAsync("UPDATE items SET n = add(n)", cancellationToken: cancellation.Token));

        // Assert
        test.Calls.ShouldBe(5);
        (await test.ValuesAsync("SELECT RAW n FROM items ORDER BY META().id")).ShouldBe([0m, 1m, 10m]);
        await test.Other.ExecuteAsync("DELETE FROM items", cancellationToken: test.Token);
    }

    private static async Task<ChangedMeanwhile> StartAsync(params string[] documents)
    {
        var test = new ChangedMeanwhile();
        await test.StartAsync(documents);
        return test;
    }

    /// <summary>
    /// A collection "items" with the documents d0, d1 and so on. The function <c>add(n)</c> returns n + 1, and its first call
    /// commits a change on another session. A statement calls it before it writes, so its snapshot is old by then.
    /// </summary>
    private sealed class ChangedMeanwhile : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
        private DocumentDatabaseEngine _engine = null!;
        private string? _change;

        internal DocumentDatabase Database { get; private set; } = null!;
        internal DocumentDatabaseSession Session { get; private set; } = null!;
        internal DocumentDatabaseSession Other { get; private set; } = null!;
        internal CancellationToken Token => _timeout.Token;
        internal Action<int>? Called { get; set; }
        internal int Calls { get; private set; }
        internal int Changes { get; private set; }

        internal async Task StartAsync(string[] documents)
        {
            var builder = DocumentDatabaseEngine.CreateBuilder("begin-again");
            builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("add", Add));
            _engine = builder.Build();
            Database = await _engine.CreateDatabaseAsync("app", Token);
            Session = await Database.CreateSessionAsync(Token);
            Other = await Database.CreateSessionAsync(Token);
            await Session.CreateCollectionAsync("items", Token);
            for (int index = 0; index < documents.Length; index++) { await ExecuteAsync($"INSERT INTO items (KEY, VALUE) VALUES ('d{index}', {documents[index]})"); }
        }

        internal void ChangeOnce(string statement) => _change = statement;

        internal async Task ExecuteAsync(string statement) => await Session.ExecuteAsync(statement, cancellationToken: Token);

        internal async Task<List<object?>> ValuesAsync(string statement)
        {
            await using var set = (DatabaseResultSet)await Session.ExecuteAsync(statement, cancellationToken: Token);
            var values = new List<object?>();
            await foreach (var row in set.GetRowsAsync(Token)) { values.Add(row.GetValue(0)); }
            return values;
        }

        public async ValueTask DisposeAsync()
        {
            await Other.DisposeAsync();
            await Session.DisposeAsync();
            await _engine.DisposeAsync();
            _timeout.Dispose();
        }

        private decimal Add(decimal value)
        {
            Calls++;
            if (_change is { } change)
            {
                _change = null;
                Changes++;
                Task.Run(async () => await Other.ExecuteAsync(change, cancellationToken: Token), Token).GetAwaiter().GetResult();
            }
            Called?.Invoke(Calls);
            return value + 1;
        }
    }
}

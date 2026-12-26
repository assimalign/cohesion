using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Live conformance for the SQLSTATE 54000 size limits (#1266).</summary>
public sealed class SqlProgramLimitConformanceTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (string name in new[] { "KeyInsertUnique", "KeyInsertNonUnique", "KeyUpdate", "KeyUpsert" })
        { yield return [name]; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: size limits preserve rows and an explicit transaction (#1266)")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_OversizedRecord_ShouldRejectBeforeApplyAndKeepTransaction(string name)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("program-limits", new());
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        foreach (string sql in Setup(name)) { await session.ExecuteAsync(sql, cancellationToken: timeout.Token); }
        await using var transaction = await session.BeginTransactionAsync(timeout.Token);
        await session.ExecuteAsync("INSERT INTO marker VALUES (9)", cancellationToken: timeout.Token);
        var before = await ReadAsync(session, timeout.Token);

        // Act
        var failure = await Should.ThrowAsync<SqlEvaluationException>(async () =>
            await session.ExecuteAsync(Statement(name), Parameters(name), timeout.Token));

        // Assert
        CheckFailure(failure.Message, failure.Diagnostics);
        transaction.State.ShouldBe(TransactionState.Active);
        session.CurrentTransaction.ShouldBeSameAs(transaction);
        (await ReadAsync(session, timeout.Token)).ShouldBe(before);
        await transaction.CommitAsync(timeout.Token);
        await using var marker = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM marker", cancellationToken: timeout.Token);
        (await SqlT1ScalarTests.ReadAsync(marker)).ShouldHaveSingleItem()[0].ShouldBe(9);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: size limits cross the wire and keep the session and transaction usable (#1266)")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_OversizedRecordOverWire_ShouldKeepConnectionAndTransaction(string name)
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = ServerTestHarness.DatabaseName, Principal = "program-limits", EndPoint = harness.Listener.EndPoint },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(TestTimeout.Token());
        foreach (string sql in Setup(name)) { await connection.ExecuteAsync(sql, cancellationToken: TestTimeout.Token()); }
        await connection.ExecuteAsync("BEGIN", cancellationToken: TestTimeout.Token());
        await connection.ExecuteAsync("INSERT INTO marker VALUES (9)", cancellationToken: TestTimeout.Token());
        var before = await connection.QueryAsync(query, cancellationToken: TestTimeout.Token());

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.ExecuteAsync(Statement(name), Parameters(name), TestTimeout.Token()));

        // Assert
        failure.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        failure.ConnectionUsable.ShouldBeTrue();
        failure.Message.ShouldNotContain("CS05042: ");
        CheckFailure(failure.Diagnostics.ShouldHaveSingleItem().Message!, failure.Diagnostics);
        var after = await connection.QueryAsync(query, cancellationToken: TestTimeout.Token());
        after.Count.ShouldBe(before.Count);
        for (int i = 0; i < before.Count; i++) { after[i][0].ShouldBe(before[i][0]); after[i][1].ShouldBe(before[i][1]); }
        await connection.ExecuteAsync("COMMIT", cancellationToken: TestTimeout.Token());
        (await connection.QueryAsync("SELECT id FROM marker", cancellationToken: TestTimeout.Token())).ShouldHaveSingleItem()[0].ShouldBe(9);
        harness.Server.Sessions.Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Conformance: a row over the page limit is stored with its value outside the row (#2156)")]
    [InlineData("Insert")]
    [InlineData("InsertSelect")]
    [InlineData("Update")]
    [InlineData("Upsert")]
    [InlineData("SetDefault")]
    public async Task ExecuteAsync_RowOverThePageLimit_ShouldStoreItOverWire(string name)
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = ServerTestHarness.DatabaseName, Principal = "large-rows", EndPoint = harness.Listener.EndPoint },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(TestTimeout.Token());
        foreach (string sql in Setup(name)) { await connection.ExecuteAsync(sql, cancellationToken: TestTimeout.Token()); }

        // Act
        await connection.ExecuteAsync(Statement(name), Parameters(name), TestTimeout.Token());

        // Assert
        var rows = await connection.QueryAsync(name == "SetDefault" ? "SELECT id, pid, value FROM c" : query, cancellationToken: TestTimeout.Token());
        string large = new('x', 9000);
        var expected = name switch
        {
            "Insert" => new object?[][] { [1, "old"], [2, "ok"], [3, large] },
            "InsertSelect" => [[1, "old"], [2, large]],
            "Update" => [[1, large]],
            "Upsert" => [[1, large], [2, "ok"]],
            _ => [[1, new string('x', 900), new string('v', 7300)]],
        };
        rows.Count.ShouldBe(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            for (int column = 0; column < expected[i].Length; column++) { rows[i][column].ShouldBe(expected[i][column]); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Row codec: a row at the record limit stays whole, one more byte moves its value out (#1266, #2156)")]
    public void Encode_AtRecordLimit_ShouldKeepTheRowWholeAndMoveTheValueOfALongerOne()
    {
        // Arrange
        var table = new Internal.SqlCatalogTable(1, "dbo", "t", [new Internal.SqlCatalogColumn("v", new DatabaseTypeInfo(DatabaseType.String))]);
        var writer = new TransactionSequence(1);
        int overhead = SqlRowCodec.Encode(table, [""], writer).Length;

        // Act
        var record = SqlRowCodec.Encode(table, [new string('x', SlottedPage.MaxRecordSize - overhead)], writer);
        var longer = SqlRowCodec.Encode(table, [new string('x', SlottedPage.MaxRecordSize - overhead + 1)], writer);

        // Assert
        record.Length.ShouldBe(SlottedPage.MaxRecordSize);
        longer.Length.ShouldBeGreaterThan(SlottedPage.MaxRecordSize);
        // A NULL takes one byte, where the longer row has the pointer.
        SqlStagedRow.GetRecord(longer).Length.ShouldBe(SqlRowCodec.Encode(table, [null], writer).Length - 1 + SqlLargeValuePointer.Size);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Row codec: a row whose values cannot move is refused over the record limit (#1266, #2156)")]
    public void Encode_FixedColumnsOverTheLimit_ShouldReportTheSize()
    {
        // Arrange: a stored INT takes five bytes, and it never moves.
        var writer = new TransactionSequence(1);
        var columns = Enumerable.Range(0, 1650).Select(index => new Internal.SqlCatalogColumn("c" + index, new DatabaseTypeInfo(DatabaseType.Int32))).ToArray();
        var table = new Internal.SqlCatalogTable(1, "dbo", "t", columns);
        int overhead = SqlRowCodec.Encode(table, new object?[columns.Length], writer).Length - columns.Length;

        // Act
        var failure = Should.Throw<SqlEvaluationException>(() => SqlRowCodec.Encode(table, [.. Enumerable.Repeat<object?>(7, columns.Length)], writer));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05042");
        failure.Message.ShouldContain("dbo.t", Case.Sensitive);
        failure.Message.ShouldContain($"size {overhead + (5 * columns.Length)} bytes, maximum size {SlottedPage.MaxRecordSize} bytes", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Index keys: the public index accepts exactly the SQL key limit (#1266)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_AtIndexKeyLimit_ShouldAcceptLimitAndRejectOneMoreByte(bool unique)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("key-limit", new());
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t (id INT, v TEXT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync($"CREATE {(unique ? "UNIQUE " : "")}INDEX ix_v ON t(v)", cancellationToken: timeout.Token);
        var key = new DatabaseKeyWriter();
        SqlRowCodec.AppendKeyValue(key, DatabaseType.String, "", Collation.Binary);
        int length = 1024 - IndexKey.From(key).Length;

        // Act
        await session.ExecuteAsync("INSERT INTO t VALUES (1, @v)", new Dictionary<string, object?> { ["v"] = new string('x', length) }, timeout.Token);
        var failure = await Should.ThrowAsync<SqlEvaluationException>(async () =>
            await session.ExecuteAsync("INSERT INTO t VALUES (2, @v)", new Dictionary<string, object?> { ["v"] = new string('x', length + 1) }, timeout.Token));

        // Assert: inserting the boundary key exercises Indexing's public insertion path too.
        failure.Code.ShouldBe("CS05042");
        failure.Message.ShouldContain("size 1025 bytes, maximum size 1024 bytes", Case.Sensitive);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM t", cancellationToken: timeout.Token);
        (await SqlT1ScalarTests.ReadAsync(result)).ShouldHaveSingleItem()[0].ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Index build: an oversized stored key leaves the catalog and connection usable (#1266)")]
    public async Task ExecuteAsync_OversizedIndexBuild_ShouldRejectWithoutPublishingIndex()
    {
        // Arrange
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = ServerTestHarness.DatabaseName, Principal = "index-limit", EndPoint = harness.Listener.EndPoint },
            ConnectionFactory = harness.Listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(TestTimeout.Token());
        foreach (string sql in Setup("KeyDdl")) { await connection.ExecuteAsync(sql, cancellationToken: TestTimeout.Token()); }

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.ExecuteAsync(Statement("KeyDdl"), cancellationToken: TestTimeout.Token()));

        // Assert
        failure.ConnectionUsable.ShouldBeTrue();
        CheckFailure(failure.Diagnostics.ShouldHaveSingleItem().Message!, failure.Diagnostics);
        // A failed build did not attach an index that could refuse this next large value.
        await connection.ExecuteAsync("INSERT INTO t VALUES (3, @value)", Parameters("KeyDdl"), TestTimeout.Token());
        (await connection.QueryAsync("SELECT id FROM t", cancellationToken: TestTimeout.Token())).Count.ShouldBe(3);
    }

    private static IEnumerable<string> Setup(string name)
    {
        yield return "CREATE TABLE marker (id INT)";
        if (name == "SetDefault")
        {
            string value = new('x', 900);
            yield return "CREATE TABLE p (id TEXT PRIMARY KEY)";
            yield return $"INSERT INTO p VALUES ('a'), ('{value}')";
            yield return $"CREATE TABLE c (id INT PRIMARY KEY, pid TEXT DEFAULT '{value}' REFERENCES p(id) ON DELETE SET DEFAULT, value TEXT)";
            yield return $"INSERT INTO c VALUES (1, 'a', '{new string('v', 7300)}')";
            yield break;
        }
        yield return "CREATE TABLE t (id INT PRIMARY KEY, value TEXT)";
        yield return "INSERT INTO t VALUES (1, 'old')";
        if (name.StartsWith("Key", StringComparison.Ordinal) && name != "KeyDdl")
        { yield return $"CREATE {(name == "KeyInsertNonUnique" ? "" : "UNIQUE ")}INDEX ix_value ON t(value)"; }
        if (name == "KeyDdl") { yield return $"INSERT INTO t VALUES (2, '{new string('x', 2000)}')"; }
    }

    private static string Statement(string name) => name switch
    {
        "InsertSelect" => "INSERT INTO t SELECT 2, @value",
        "Update" or "KeyUpdate" => "UPDATE t SET value = @value WHERE id = 1",
        "Upsert" or "KeyUpsert" => "INSERT INTO t VALUES (2, 'ok'), (1, 'new') ON CONFLICT(id) DO UPDATE SET value = @value",
        "SetDefault" => "DELETE FROM p WHERE id = 'a'",
        "KeyDdl" => "CREATE INDEX ix_value ON t(value)",
        _ => "INSERT INTO t VALUES (2, 'ok'), (3, @value)",
    };

    private static Dictionary<string, object?> Parameters(string name)
        => new() { ["value"] = new string('x', name.StartsWith("Key", StringComparison.Ordinal) ? 2000 : 9000) };

    private const string query = "SELECT id, value FROM t ORDER BY id";

    private static async Task<string> ReadAsync(SqlDatabaseSession session, CancellationToken cancellationToken)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: cancellationToken);
        var rows = await SqlT1ScalarTests.ReadAsync(result);
        return string.Join("|", rows.Select(row => string.Join(",", row)));
    }

    private static void CheckFailure(string message, IReadOnlyList<Diagnostic> diagnostics)
    {
        diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05042");
        diagnostics[0].Severity.ShouldBe(DiagnosticSeverity.Error);
        message.ShouldBe(diagnostics[0].Message);
        message.ShouldContain("dbo.t", Case.Sensitive);
        message.ShouldContain("maximum size 1024 bytes", Case.Sensitive);
        // Nonzero ASCII adds exactly one encoded byte per character.
        var key = new DatabaseKeyWriter();
        SqlRowCodec.AppendKeyValue(key, DatabaseType.String, new string('x', 2000), Collation.Binary);
        int size = IndexKey.From(key).Length;
        message.ShouldContain($"size {size} bytes", Case.Sensitive);
    }
}

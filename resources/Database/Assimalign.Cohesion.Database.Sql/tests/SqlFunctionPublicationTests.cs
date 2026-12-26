using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises SQL scalar functions across the catalog publication boundary.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlFunctionPublicationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Replacing or dropping a function invalidates its signature once at commit")]
    public async Task ExecuteAsync_ReplacementAndDrop_ShouldNotifyOnlyCommittedChanges()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-invalidation", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        var changed = new List<string>();
        database.Catalog.FunctionInvalidated += changed.Add;
        await ExecuteAsync(writer, "CREATE FUNCTION advance(p INT) RETURNS INT VOLATILE RETURN p + 1");
        await ExecuteAsync(writer, "CREATE VIEW answers AS SELECT advance(1) AS n");
        string signature = database.Catalog.Functions.ShouldHaveSingleItem().Signature;
        ulong generation = database.Catalog.DdlGeneration;
        const string replace = "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT STABLE STRICT RETURN p + 2";
        const string metadata = "SELECT VOLATILITY FROM COHESION_SCHEMA.FUNCTIONS WHERE FUNCTION_NAME = 'advance'";
        const string throughView = "SELECT n, advance(1) FROM answers";
        (await RowsAsync(reader, throughView)).ShouldBe([[2, 2]]);

        // Act
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, replace);
        (await RowsAsync(writer, throughView)).ShouldBe([[3, 3]]);
        (await RowsAsync(reader, throughView)).ShouldBe([[2, 2]]);
        (await RowsAsync(writer, metadata)).ShouldBe([["STABLE"]]);
        (await RowsAsync(reader, metadata)).ShouldBe([["VOLATILE"]]);
        changed.ShouldBeEmpty();
        await ExecuteAsync(writer, "ROLLBACK");

        // Assert
        changed.ShouldBeEmpty();
        database.Catalog.DdlGeneration.ShouldBe(generation);
        (await RowsAsync(writer, throughView)).ShouldBe([[2, 2]]);
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, replace);
        changed.ShouldBeEmpty();
        await ExecuteAsync(writer, "COMMIT");
        changed.ShouldBe([signature]);
        database.Catalog.DdlGeneration.ShouldBe(generation + 1);
        (await RowsAsync(reader, throughView)).ShouldBe([[3, 3]]);
        (await RowsAsync(reader, metadata)).ShouldBe([["STABLE"]]);
        await ExecuteAsync(writer, "DROP VIEW answers");
        await ExecuteAsync(writer, "DROP FUNCTION advance(INT)");
        changed.ShouldBe([signature, signature]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - ROLLBACK TO discards a pending function replacement and restores write admission")]
    public async Task ExecuteAsync_ReplacementAfterSavepoint_ShouldUndoAtThatScope()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-savepoint", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(n INT)");
        await ExecuteAsync(session, "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1");
        int changes = 0;
        database.Catalog.FunctionInvalidated += _ => changes++;
        const string replace = "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2";
        await ExecuteAsync(session, "BEGIN");
        await ExecuteAsync(session, "SAVEPOINT before_change");
        await ExecuteAsync(session, replace);
        (await RowsAsync(session, "SELECT advance(1)")).ShouldBe([[3]]);
        await RefuseAsync(session, "INSERT INTO t VALUES(1)", "CS04003");
        await RefuseAsync(session, "SET CONSTRAINTS ALL DEFERRED", "CS04003");
        await RefuseAsync(session, replace, "CS04003");

        // Act
        await ExecuteAsync(session, "ROLLBACK TO SAVEPOINT before_change");
        await ExecuteAsync(session, "INSERT INTO t VALUES(advance(1))");
        await RefuseAsync(session, replace, "CS04003");
        await ExecuteAsync(session, "COMMIT");

        // Assert
        changes.ShouldBe(0);
        (await RowsAsync(session, "SELECT n FROM t")).ShouldBe([[2]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A staged replacement cannot overwrite a catalog change made without the definition lease")]
    public async Task CommitAsync_ConcurrentReplacement_ShouldPreserveWinner()
    {
        // Arrange: SQL definition statements wait for the staged transaction, so the competing
        // change is written to the catalog directly, without the definition lease.
        await using var engine = SqlDatabaseEngine.Create("function-conflict", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1");
        int changes = 0;
        database.Catalog.FunctionInvalidated += _ => changes++;
        await using var transaction = await writer.BeginTransactionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2");
        var previous = database.Catalog.Functions.Single();
        await database.Catalog.ReplaceFunctionAsync(previous, WithBody(previous, previous.Body.Replace('1', '3')), null,
            static () => { }, CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => transaction.CommitAsync(CancellationToken.None).AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04064");
        changes.ShouldBe(1);
        (await RowsAsync(writer, "SELECT advance(1)")).ShouldBe([[4]]);
        database.Coordinator.PairedTransactionCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An interrupted catalog flush recovers the original function and every dependent")]
    public async Task OpenDatabaseAsync_UnconfirmedReplacement_ShouldRecoverOldDefinitionAndDependents()
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true) { LoseUnconfirmedJournalOnReopen = true };
        await using var engine = SqlDatabaseEngine.Create("function-crash", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedDependentsAsync(session);
        await ExecuteAsync(session, "CREATE UNIQUE INDEX ix_guard ON guarded(id) WHERE advance(id) > 0");
        ulong generation = database.Catalog.DdlGeneration;
        var changed = new List<string>();
        database.Catalog.FunctionInvalidated += changed.Add;

        // Act
        using (var fault = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1, databaseName: "db"))
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(() =>
                ExecuteAsync(session, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT IMMUTABLE RETURN p + 3"));
            fault.Remaining.ShouldBe(0);
        }
        database.IsOffline.ShouldBeTrue();
        var reopened = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await reopened.CreateSessionAsync(CancellationToken.None);

        // Assert
        changed.ShouldBeEmpty();
        reopened.Catalog.DdlGeneration.ShouldBe(generation);
        await VerifyOriginalAsync(reader);
        await RefuseAsync(reader, "INSERT INTO guarded(id) VALUES(1)", "CS03037");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Legacy scalar metadata and a replaced table reader survive reopen")]
    public async Task OpenDatabaseAsync_LegacyAndReplacedFunctions_ShouldPreserveResultsAndDependencies()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var first = SqlDatabaseEngine.Create("function-format", new() { StorageStrategy = storage });
        var original = await first.CreateDatabaseAsync("db", CancellationToken.None);
        original.Catalog.RecordSpaceFormatVersion.ShouldBe(54);
        // Write the existing kind-10 shape directly, without going through the new declaration path.
        await original.Catalog.CreateFunctionAsync(new SqlCatalogFunction("legacy_step",
            SqlDefinitionBinder.Signature("legacy_step", [SqlType.Integer]), ["P"], ["INTEGER"], "INTEGER",
            "IMMUTABLE", false, "P + 1", [], DatabaseObjectOwner.Adhoc, null), CancellationToken.None);
        var nextStorage = storage.CaptureDurableImages();
        await using var second = SqlDatabaseEngine.Create("function-format", new() { StorageStrategy = nextStorage });
        var copy = await second.OpenDatabaseAsync("db", CancellationToken.None);
        await using var writer = await copy.CreateSessionAsync(CancellationToken.None);
        (await RowsAsync(writer, "SELECT legacy_step(4)")).ShouldBe([[5]]);
        // Earlier records retained the spelling but did not record whether it was delimited.
        await ExecuteAsync(writer, "CREATE OR REPLACE FUNCTION legacy_step(\"P\" INT) RETURNS INT IMMUTABLE RETURN \"P\" + 1");
        await ExecuteAsync(writer, "CREATE TABLE old_data(k INT, v INT)");
        await ExecuteAsync(writer, "CREATE TABLE new_data(k INT, v INT)");
        await ExecuteAsync(writer, "INSERT INTO new_data VALUES(4, 40)");
        await ExecuteAsync(writer, "CREATE VIEW readings AS SELECT k, v FROM new_data");
        await ExecuteAsync(writer, "CREATE FUNCTION fetch_reading(p INT) RETURNS INT STABLE RETURN (SELECT v FROM old_data WHERE k = p)");
        await ExecuteAsync(writer, "CREATE VIEW answer AS SELECT fetch_reading(4) AS n");
        (await RowsAsync(writer, "SELECT n FROM answer")).ShouldBe([[null]]);

        // Act
        await ExecuteAsync(writer, "CREATE OR REPLACE FUNCTION fetch_reading(p INT) RETURNS INT LANGUAGE SQL STABLE STRICT " +
            "BEGIN ATOMIC RETURN (SELECT legacy_step(v) FROM readings WHERE k = p); END");
        await ExecuteAsync(writer, "DROP TABLE old_data");
        await using var third = SqlDatabaseEngine.Create("function-format", new() { StorageStrategy = nextStorage.CaptureDurableImages() });
        var reopened = await third.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await reopened.CreateSessionAsync(CancellationToken.None);

        // Assert
        reopened.Catalog.RecordSpaceFormatVersion.ShouldBe(54);
        (await RowsAsync(reader, "SELECT n, fetch_reading(NULL) FROM answer")).ShouldBe([[41, null]]);
        await RefuseAsync(reader, "DROP FUNCTION legacy_step(INT)", "CS03302", "fetch_reading");
        await RefuseAsync(reader, "DROP VIEW readings", "CS03302", "fetch_reading");
        await RefuseAsync(reader, "DROP FUNCTION fetch_reading(INT)", "CS03302", "answer");
    }

    private static async Task SeedDependentsAsync(SqlDatabaseSession session)
    {
        await ExecuteAsync(session, "CREATE FUNCTION advance(p INT) RETURNS INT IMMUTABLE RETURN p + 1");
        await ExecuteAsync(session, "CREATE FUNCTION wrapped(p INT) RETURNS INT IMMUTABLE RETURN advance(p)");
        await ExecuteAsync(session, "CREATE TABLE guarded(id INT, n INT DEFAULT wrapped(1), CHECK(wrapped(id) > 0))");
        await ExecuteAsync(session, "CREATE VIEW shown AS SELECT id, n, wrapped(n) AS result_value FROM guarded");
        await ExecuteAsync(session, "INSERT INTO guarded(id) VALUES(1)");
        (await RowsAsync(session, "SELECT * FROM shown")).ShouldBe([[1, 2, 3]]);
    }

    private static async Task VerifyOriginalAsync(SqlDatabaseSession session)
    {
        (await RowsAsync(session, "SELECT advance(1), wrapped(1)")).ShouldBe([[2, 2]]);
        await RefuseAsync(session, "INSERT INTO guarded(id) VALUES(-2)", "CS03038");
        await ExecuteAsync(session, "INSERT INTO guarded(id) VALUES(2)");
        (await RowsAsync(session, "SELECT * FROM shown ORDER BY id")).ShouldBe([[1, 2, 3], [2, 2, 3]]);
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken = default)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
    }

    internal static SqlCatalogFunction WithBody(SqlCatalogFunction function, string body)
        => new(function.Name, function.Signature, function.ParameterNames, function.ParameterTypes, function.ReturnType,
            function.Volatility, function.IsStrict, body, function.Dependencies, function.Owner, function.OwningSchema,
            function.BodyFunctionCalls);

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken = default)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: cancellationToken)).ShouldBeAssignableTo<DatabaseResultSet>(sql);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code,
        string? dependent = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
            result.Status.ShouldBe(DatabaseResultStatus.Error, sql);
            var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe(code, sql);
            if (dependent is not null) { diagnostic.Message.ShouldNotBeNull().ShouldContain(dependent); }
        }
        catch (DatabaseException failure)
        {
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code, sql);
            if (dependent is not null) { failure.Message.ShouldContain(dependent); }
        }
    }
}

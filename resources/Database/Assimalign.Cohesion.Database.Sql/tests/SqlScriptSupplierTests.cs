using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlScriptSupplierTests
{
    private const string create = "CREATE TABLE steps (n INT); INSERT INTO steps VALUES (1)";
    private const string append = "UPDATE steps SET n = n * 10 + ";
    private const string interrupted = create + "; INSERT INTO needed VALUES (2)";

    [Fact(DisplayName = "Cohesion Test [Sql] - Supplied scripts run in position and the session closes after the callback")]
    public async Task BuildAsync_MixedDeclaration_ShouldExpandBeforeExecutingInOrder()
    {
        // Arrange
        SqlDatabaseSession? borrowed = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = Builder().AddDatabase("app", database => database
            .Script("a", create)
            .Scripts(async (session, receipts, token) =>
            {
                borrowed = session;
                token.ShouldBe(timeout.Token);
                receipts.ShouldBeEmpty();
                (await ReadAsync<string>(session,
                    "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'steps'", token)).ShouldBeEmpty();
                return [new("b1", append + "2"), new("b2", append + "3")];
            })
            .Script("c", append + "4"));

        // Act
        await using var engine = await builder.BuildAsync(timeout.Token);

        // Assert
        var closed = borrowed.ShouldNotBeNull();
        closed.State.ShouldBe(SessionState.Closed);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await closed.ExecuteAsync("SELECT 1"));
        failure.Diagnostics[0].Code.ShouldBe("CK07004");
        var database = await engine.OpenDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        (await ReadAsync<int>(session, "SELECT n FROM steps")).ShouldBe([1234]);
        database.Catalog.ScriptState.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Every supplier sees the same ordered immutable history, including omitted names")]
    public async Task BuildAsync_Reopen_ShouldSnapshotAllReceiptsAndRunSuppliersOnce()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var first = await Builder(storage).AddDatabase("app", db => db
            .Script("z", create)
            .Scripts((_, receipts, _) =>
            {
                receipts.ShouldBeEmpty();
                return Batch(new SqlScript("a", append + "2"), new SqlScript("Z", append + "3"));
            })).BuildAsync()) { }
        var callbacks = new List<int>();
        SqlDatabaseSession? previous = null;
        IReadOnlyList<SqlScriptReceipt>? snapshot = null;
        var builder = Builder(storage.CaptureDurableImages()).AddDatabase("app", db => db
            .Script("before", append + "4")
            .Scripts(async (session, receipts, token) =>
            {
                callbacks.Add(1);
                previous = session;
                snapshot = receipts;
                (await ReadAsync<int>(session, "SELECT n FROM steps", token)).ShouldBe([123]);
                return [new("a", append + "2"), new("middle", append + "5")];
            })
            .Scripts(async (session, receipts, token) =>
            {
                callbacks.Add(2);
                previous.ShouldNotBeNull().State.ShouldBe(SessionState.Closed);
                session.ShouldNotBeSameAs(previous);
                receipts.ShouldBeSameAs(snapshot);
                (await ReadAsync<int>(session, "SELECT n FROM steps", token)).ShouldBe([123]);
                return [];
            })
            .Script("after", append + "6"));

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        callbacks.ShouldBe([1, 2]);
        var history = snapshot.ShouldNotBeNull();
        history.Select(receipt => receipt.Name).ShouldBe(["Z", "a", "z"]);
        history.ShouldAllBe(receipt => receipt.IsComplete);
        Should.Throw<NotSupportedException>(() => ((IList<SqlScriptReceipt>)history).Clear());
        var database = await engine.OpenDatabaseAsync("app");
        await using var reader = await database.CreateSessionAsync();
        (await ReadAsync<int>(reader, "SELECT n FROM steps")).ShouldBe([123456]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Callbacks at one position retain their order and their returned values")]
    public async Task BuildAsync_AdjacentSuppliers_ShouldSnapshotEachBatchBeforeTheNextCall()
    {
        // Arrange
        var batch = new List<SqlScript> { new("first", create) };
        var builder = Builder().AddDatabase("app", db => db
            .Scripts((_, _, _) => ValueTask.FromResult<IReadOnlyList<SqlScript>>(batch))
            .Scripts((_, _, _) =>
            {
                batch[0] = new("second", append + "2");
                return ValueTask.FromResult<IReadOnlyList<SqlScript>>(batch);
            }));

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        var database = await engine.OpenDatabaseAsync("app");
        await using var reader = await database.CreateSessionAsync();
        (await ReadAsync<int>(reader, "SELECT n FROM steps")).ShouldBe([12]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Omission preserves an interrupted receipt and identical SQL resumes the prefix")]
    public async Task BuildAsync_InterruptedSupply_ShouldAllowOmissionRejectChangesAndResume()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var initial = Builder(storage).AddDatabase("app", db => db.Scripts((_, _, _) => Batch(new SqlScript("step", interrupted))));
        await Should.ThrowAsync<DatabaseException>(async () => await initial.BuildAsync());
        var image = storage.CaptureDurableImages();

        // Act
        await using (var omitted = await Builder(image).AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            var receipt = receipts.ShouldHaveSingleItem();
            receipt.Name.ShouldBe("step");
            receipt.IsComplete.ShouldBeFalse();
            return Batch();
        })).BuildAsync())
        {
            var database = await omitted.OpenDatabaseAsync("app");
            database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(2);
            database.Catalog.ScriptState.ShouldBeNull();
        }
        image = image.CaptureDurableImages();
        var changed = Builder(image).AddDatabase("app", db => db.Script("earlier", "CREATE TABLE needed (n INT)")
            .Scripts((_, _, _) => Batch(new SqlScript("step", interrupted + " "))));
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await changed.BuildAsync());

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
        await using var resumed = await Builder(image.CaptureDurableImages()).AddDatabase("app", db => db
            .Script("earlier", "CREATE TABLE needed (n INT)")
            .Scripts((session, receipts, _) =>
            {
                receipts.ShouldHaveSingleItem().IsComplete.ShouldBeFalse();
                session.Database.Catalog.Tables.ShouldHaveSingleItem().Name.ShouldBe("steps");
                return Batch(new SqlScript("step", interrupted));
            })).BuildAsync();
        var current = await resumed.OpenDatabaseAsync("app");
        await using var reader = await current.CreateSessionAsync();
        (await ReadAsync<int>(reader, "SELECT n FROM steps")).ShouldBe([1]);
        (await ReadAsync<int>(reader, "SELECT n FROM needed")).ShouldBe([2]);
        current.Catalog.Scripts.Single(receipt => receipt.Name == "step").CompletedStatements.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Failure of the first statement leaves a receipt with an empty prefix")]
    public async Task BuildAsync_FirstStatementFailure_ShouldExposeAnIncompleteReceiptToVerify()
    {
        // Arrange
        const string sql = "INSERT INTO missing_table VALUES (1)";
        var storage = new CrashCaptureSqlStorageStrategy();
        var initial = Builder(storage).AddDatabase("app", db => db.Scripts((_, _, _) => Batch(new SqlScript("step", sql))));
        await Should.ThrowAsync<DatabaseException>(async () => await initial.BuildAsync());
        bool called = false;
        var verify = Builder(storage.CaptureDurableImages()).AddDatabase("app", db =>
        {
            db.Provisioning = SqlProvisioningMode.Verify;
            db.Scripts((session, receipts, _) =>
            {
                called = true;
                receipts.ShouldHaveSingleItem().IsComplete.ShouldBeFalse();
                session.Database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(0);
                return Batch(new SqlScript("step", sql));
            });
        });

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await verify.BuildAsync());

        // Assert
        called.ShouldBeTrue();
        failure.Diagnostics[0].Code.ShouldBe("CS03202");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Verify runs suppliers and requires matching completed receipts without execution")]
    [InlineData("matching")]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("empty")]
    public async Task BuildAsync_VerifySupply_ShouldRequireMatchingCompletedReceipts(string scenario)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var seed = await Builder(storage).AddDatabase("app", db => db.Script("seed", create)).BuildAsync()) { }
        var image = storage.CaptureDurableImages();
        int calls = 0;
        var verify = Builder(image).AddDatabase("app", db =>
        {
            db.Provisioning = SqlProvisioningMode.Verify;
            db.Scripts((_, receipts, _) =>
            {
                calls++;
                receipts.ShouldHaveSingleItem().IsComplete.ShouldBeTrue();
                return scenario switch
                {
                    "matching" => Batch(new SqlScript("seed", create)),
                    "missing" => Batch(new SqlScript("other", append + "2")),
                    "changed" => Batch(new SqlScript("seed", append + "2")),
                    _ => Batch(),
                };
            });
        });

        // Act
        if (scenario is "missing" or "changed")
        {
            var failure = await Should.ThrowAsync<SqlScriptException>(async () => await verify.BuildAsync());
            failure.Diagnostics[0].Code.ShouldBe("CS03202");
        }
        else { await using var verified = await verify.BuildAsync(); }

        // Assert
        calls.ShouldBe(1);
        await using var reopened = await Builder(image.CaptureDurableImages()).BuildAsync();
        var database = await reopened.OpenDatabaseAsync("app");
        database.Catalog.Scripts.ShouldHaveSingleItem().Name.ShouldBe("seed");
        await using var session = await database.CreateSessionAsync();
        (await ReadAsync<int>(session, "SELECT n FROM steps")).ShouldBe([1]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A matching static marker cannot bypass the expanded declaration")]
    public async Task BuildAsync_SuppliedScripts_ShouldIgnoreTheStaticMarker()
    {
        // Arrange: a matching marker alone proves nothing about the supplied scripts.
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var seed = await Builder(storage).AddDatabase("app").BuildAsync())
        {
            var database = await seed.OpenDatabaseAsync("app");
            string hash = SqlDeclaredScript.Hash([new SqlDeclaredScript("script", create, new SqlQueryParserOptions())]);
            await database.Catalog.SaveScriptStateAsync(new SqlCatalogScriptState(hash, database.Catalog.DdlGeneration));
        }

        // Act
        await using var engine = await Builder(storage.CaptureDurableImages()).AddDatabase("app", db =>
            db.Scripts((_, _, _) => Batch(new SqlScript("script", create)))).BuildAsync();

        // Assert
        var current = await engine.OpenDatabaseAsync("app");
        current.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(2);
        current.Catalog.ScriptState.ShouldNotBeNull().Generation.ShouldBeLessThan(current.Catalog.DdlGeneration);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Refusing a supplied batch leaves even preceding static scripts unstarted")]
    [InlineData("null list", "CS03206", "null list")]
    [InlineData("default", "CS03206", "name")]
    [InlineData("null name", "CS03206", "name")]
    [InlineData("blank name", "CS03206", "name")]
    [InlineData("long name", "CS03206", "128")]
    [InlineData("null SQL", "CS03206", "SQL")]
    [InlineData("blank SQL", "CS03206", "SQL")]
    [InlineData("earlier static", "CS03206", "first")]
    [InlineData("later static", "CS03206", "last")]
    [InlineData("other supplier", "CS03206", "another")]
    [InlineData("same batch", "CS03206", "valid")]
    [InlineData("transaction", "CS03203", "transaction")]
    [InlineData("nesting", "CS00006", "invalid")]
    [InlineData("syntax", null, "invalid")]
    public async Task BuildAsync_InvalidSupply_ShouldRefuseBeforeAnyStatement(string scenario, string? code, string detail)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = Builder(storage);
        builder.Options.ExpressionNestingLimit = 32;
        builder.AddDatabase("app", db => db.Script("first", create)
            .Scripts((_, _, _) => Batch(new SqlScript("another", append + "2")))
            .Scripts((_, _, _) =>
            {
                if (scenario == "null list") { return ValueTask.FromResult<IReadOnlyList<SqlScript>>(null!); }
                SqlScript entry = scenario switch
                {
                    "default" => default,
                    "null name" => new(null!, "SELECT 1"),
                    "blank name" => new("  ", "SELECT 1"),
                    "long name" => new(new string('a', 129), "SELECT 1"),
                    "null SQL" => new("invalid", null!),
                    "blank SQL" => new("invalid", "  "),
                    "earlier static" => new("first", "SELECT 1"),
                    "later static" => new("last", "SELECT 1"),
                    "other supplier" => new("another", "SELECT 1"),
                    "same batch" => new("valid", "SELECT 1"),
                    "transaction" => new("invalid", "SELECT 1; BEGIN;"),
                    "nesting" => new("invalid", "SELECT " + new string('(', 64) + "1" + new string(')', 64)),
                    _ => new("invalid", "SELECT 1; CREATE TABLE ("),
                };
                return Batch(new SqlScript("valid", append + "3"), entry);
            })
            .Script("last", append + "4"));

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync());

        // Assert
        if (code is not null) { failure.Diagnostics[0].Code.ShouldBe(code); }
        failure.Message.ShouldContain(detail, Case.Sensitive);
        if (scenario is "syntax" or "nesting")
        {
            var cause = failure.InnerException.ShouldBeOfType<DatabaseParseException>();
            failure.Diagnostics[0].ShouldBeSameAs(cause.Diagnostics[0]);
        }
        await AssertUnstartedAsync(storage);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ownership applies to scripts returned after the database opens")]
    [InlineData("DROP SCHEMA dbo CASCADE")]
    [InlineData("DROP TABLE owned")]
    public async Task BuildAsync_SuppliedOwnershipConflict_ShouldPrecedeTypedApply(string sql)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = Builder(storage).AddDatabase("app", db => db
            .Schema(schema => schema.Table<Row>("owned", table => table.Key(row => row.Id)))
            .Script("seed", create)
            .Scripts((_, _, _) => Batch(new SqlScript("drop", sql))));

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync());

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03205");
        failure.Message.ShouldContain("No declared script ran", Case.Sensitive);
        await AssertUnstartedAsync(storage);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Script supplier registration rejects null and freezes with the builder")]
    public async Task Scripts_BuilderLifecycle_ShouldCheckNullLengthAndFreeze()
    {
        // Arrange
        SqlDatabaseBuilder? captured = null;
        string longest = new('a', 128);
        var builder = Builder().AddDatabase("app", db =>
        {
            captured = db;
            Should.Throw<ArgumentNullException>(() => db.Scripts(null!));
            db.Scripts((_, _, _) => Batch(new SqlScript(longest, create))).ShouldBeSameAs(db);
        });

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        Should.Throw<InvalidOperationException>(() => captured.ShouldNotBeNull().Scripts((_, _, _) => Batch()));
        (await engine.OpenDatabaseAsync("app")).Catalog.Scripts.ShouldHaveSingleItem().Name.ShouldBe(longest);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A later database's supplier failure preserves earlier database commits")]
    public async Task BuildAsync_SupplierThrows_ShouldCloseSessionPropagateAndStopProvisioning()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        SqlDatabaseSession? borrowed = null;
        bool later = false;
        var expected = new InvalidOperationException("supplier failed");
        var builder = Builder(storage)
            .AddDatabase("earlier", db => db.Script("first", create))
            .AddDatabase("app", db => db.Script("first", create).Scripts(async (session, receipts, _) =>
            {
                receipts.ShouldBeEmpty();
                borrowed = session;
                await Task.Yield();
                throw expected;
            }))
            .AddDatabase("later", db => db.Scripts((_, _, _) => { later = true; return Batch(); }));

        // Act
        var failure = await Should.ThrowAsync<InvalidOperationException>(async () => await builder.BuildAsync());

        // Assert
        failure.ShouldBeSameAs(expected);
        borrowed.ShouldNotBeNull().State.ShouldBe(SessionState.Closed);
        later.ShouldBeFalse();
        await using var reopened = await Builder(storage.CaptureDurableImages()).BuildAsync();
        var first = await reopened.OpenDatabaseAsync("earlier");
        first.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(2);
        (await reopened.OpenDatabaseAsync("app")).Catalog.Scripts.ShouldBeEmpty();
        await Should.ThrowAsync<DatabaseNotFoundException>(async () => await reopened.OpenDatabaseAsync("later"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cancellation during supply closes the session and stops later callbacks")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_CanceledSupplier_ShouldPreserveTokenAndLeaveScriptsUnstarted(bool observesToken)
    {
        // Arrange
        using var canceled = new CancellationTokenSource();
        var storage = new CrashCaptureSqlStorageStrategy();
        SqlDatabaseSession? borrowed = null;
        bool later = false;
        var builder = Builder(storage).AddDatabase("app", db => db.Script("first", create)
            .Scripts(async (session, _, token) =>
            {
                borrowed = session;
                token.ShouldBe(canceled.Token);
                await Task.Yield();
                canceled.Cancel();
                if (observesToken) { token.ThrowIfCancellationRequested(); }
                return [new("second", append + "2")];
            })
            .Scripts((_, _, _) => { later = true; return Batch(); }));

        // Act
        var failure = await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(canceled.Token));

        // Assert
        failure.CancellationToken.ShouldBe(canceled.Token);
        borrowed.ShouldNotBeNull().State.ShouldBe(SessionState.Closed);
        later.ShouldBeFalse();
        await AssertUnstartedAsync(storage);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation between supplied statements leaves the committed prefix resumable")]
    public async Task BuildAsync_CanceledBetweenStatements_ShouldResumeAtSecondStatement()
    {
        // Arrange
        using var canceled = new CancellationTokenSource();
        var storage = new CrashCaptureSqlStorageStrategy();
        var initial = Builder(storage).AddDatabase("app", db => db.Scripts((_, _, _) => Batch(new SqlScript("step", create))));
        SqlPlanExecutor.AfterSelfCommit = canceled.Cancel;

        // Act
        try { await Should.ThrowAsync<OperationCanceledException>(async () => await initial.BuildAsync(canceled.Token)); }
        finally { SqlPlanExecutor.AfterSelfCommit = null; }

        // Assert
        await using var resumed = await Builder(storage.CaptureDurableImages()).AddDatabase("app", db =>
            db.Scripts((session, receipts, _) =>
            {
                receipts.ShouldHaveSingleItem().IsComplete.ShouldBeFalse();
                session.Database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(1);
                return Batch(new SqlScript("step", create));
            })).BuildAsync();
        var database = await resumed.OpenDatabaseAsync("app");
        database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(2);
        await using var reader = await database.CreateSessionAsync();
        (await ReadAsync<int>(reader, "SELECT n FROM steps")).ShouldBe([1]);
    }

    private static SqlDatabaseEngineBuilder Builder(CrashCaptureSqlStorageStrategy? storage = null)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("supplier");
        if (storage is not null) { builder.Options.StorageStrategy = storage; }
        return builder;
    }

    private static ValueTask<IReadOnlyList<SqlScript>> Batch(params SqlScript[] scripts)
        => ValueTask.FromResult<IReadOnlyList<SqlScript>>(scripts);

    private static async Task AssertUnstartedAsync(CrashCaptureSqlStorageStrategy storage)
    {
        await using var engine = await Builder(storage.CaptureDurableImages()).BuildAsync();
        var database = await engine.OpenDatabaseAsync("app");
        database.Catalog.Tables.ShouldBeEmpty();
        database.Catalog.Scripts.ShouldBeEmpty();
        database.Catalog.SchemaState.ShouldBeNull();
        database.Catalog.ScriptState.ShouldBeNull();
    }

    private static async Task<List<T>> ReadAsync<T>(SqlDatabaseSession session, string sql, CancellationToken token = default)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var values = new List<T>();
        await foreach (var row in result.GetRowsAsync(token)) { values.Add(row.GetValue(0).ShouldBeOfType<T>()); }
        return values;
    }

    private sealed class Row
    {
        public int Id { get; set; }
    }
}

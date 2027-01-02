using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

[Collection(nameof(SqlChangeLogCollection))]
public sealed partial class SqlChangeLogTests
{
    private static void DeepExpression(SqlChangeLogBuilder log)
    {
        string expression = new string('(', 400) + "42" + new string(')', 400);
        log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
        log.ChangeSet("deep").Sql($"INSERT INTO items VALUES ({expression})");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should rehearse deep SQL allowed by the application")]
    public async Task BuildAsync_RaisedNestingLimit_ShouldApplyDeepExpression()
    {
        // Arrange
        var builder = Builder();
        builder.Options.ExpressionNestingLimit = 512;
        builder.AddDatabase("app", db => db.ChangeLog(DeepExpression));

        // Act
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        (await ValuesAsync(engine, "SELECT Id FROM items")).ShouldBe([42]);
        (await ValuesAsync(engine, recordedIds)).ShouldBe(["items", "deep"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should enforce the application nesting limit before any script runs")]
    public async Task BuildAsync_DefaultNestingLimit_ShouldRefuseDeepExpressionBeforeBootstrap()
    {
        // Arrange
        var builder = Builder().AddDatabase("app", db => db
            .Script("before", "CREATE TABLE earlier (Id INT)")
            .ChangeLog(DeepExpression));

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS00006");
        failure.Message.ShouldContain("cl1.1.apply.deep", Case.Sensitive);
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should close the failed rehearsal and leave no tables or receipts")]
    public async Task BuildAsync_WrongColumn_ShouldDisposeRehearsalAndLeaveNoReceipt()
    {
        // Arrange
        await using (var empty = await Builder().AddDatabase("app").BuildAsync(CancellationToken.None)) { }
        var sources = EventSource.GetSources();
        using var events = new EventSourceRecorder(sources.Single(s => s.Name == "Assimalign.Cohesion.Database"), EventLevel.Informational);
        using var scripts = new EventSourceRecorder(sources.Single(s => s.Name == "Assimalign.Cohesion.Database.Sql"), EventLevel.Informational);
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("earlier", "CREATE TABLE earlier (Id INT)");
            db.ChangeLog(log =>
            {
                log.ChangeSet("first").Sql("SELECT 1");
                log.ChangeSet("fill-notes").Sql("""
                    CREATE TABLE items (Id INT);
                    ALTER TABLE items ADD COLUMN Note TEXT;
                    UPDATE items SET Notes = 'missing';
                    """);
                log.ChangeSet("last").Sql("SELECT 2");
            });
        });

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        failure.Message.ShouldContain("changelog");
        failure.Message.ShouldContain("app");
        failure.Message.ShouldContain("The change log failed on an empty database before anything was changed.", Case.Sensitive);
        failure.Message.ShouldContain("Script 'fill-notes', statement 3 failed.", Case.Sensitive);
        var applied = scripts.Events.Where(e => e.EventName == "ScriptApplied").ShouldHaveSingleItem();
        (applied.Payload is ["rehearsal", "app", "first", _]).ShouldBeTrue();
        events.Events.Any(e => e.EventName == "DatabaseClosed" && e.Payload is ["rehearsal", _, "app"]).ShouldBeTrue();
        events.Events.Any(e => e.EventName == "EngineDisposeStop" && e.Payload is ["rehearsal", _, "Success", 0, _]).ShouldBeTrue();
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should refuse a view that cannot run twice before any real script")]
    public async Task BuildAsync_OneTimeView_ShouldExplainRunOnChangeBeforeBootstrap()
    {
        // Arrange
        static void Declare(SqlChangeLogBuilder log)
        {
            CreateItems(log);
            log.ChangeSet("v").RunOnChange().Sql("CREATE VIEW V AS SELECT Id FROM items");
        }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
        {
            await using var engine = await ApplyAsync(Declare);
        });

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03033");
        error.Message.ShouldBe("SQL engine 'changelog', database 'app', change log. " +
            "Change set 'v' must be able to run again because RunOnChange() repeats it. " +
            "For example, use CREATE OR REPLACE VIEW. " +
            "CS03033: Script 'v (repeat)', statement 1 failed. A relation with this view name already exists.");
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should repeat a view in place even when another ID uses the repeat name")]
    public async Task BuildAsync_RepeatNameTaken_ShouldRehearseTwiceAndApplyOnce()
    {
        // Arrange
        await using (var empty = await Builder().AddDatabase("app").BuildAsync(CancellationToken.None)) { }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Sql");
        using var scripts = new EventSourceRecorder(source, EventLevel.Informational);

        // Act
        await using var engine = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("v").RunOnChange().Sql("DROP VIEW IF EXISTS V; CREATE VIEW V AS SELECT Id FROM items");
            log.ChangeSet("v (repeat)").Sql("INSERT INTO items VALUES (42)");
        });

        // Assert
        scripts.Events.Where(e => e.EventName == "ScriptApplied").Select(e => e.Payload![2]).ShouldBe(
            ["items", "v", "v (repeat).", "v (repeat)", "cl1.log", "cl1.1.apply.items", "cl1.1.apply.v", "cl1.1.apply.v (repeat)"]);
        (await ValuesAsync(engine, "SELECT Id FROM V")).ShouldBe([42]);
        (await ValuesAsync(engine, recordedIds)).ShouldBe(["items", "v", "v (repeat)"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should name the middle change set refused before execution")]
    [InlineData("CREATE TABLE (", "Database 'app' could not parse script 'middle'.")]
    [InlineData("BEGIN", "CS03203: Script 'middle' cannot contain transaction-control statements.")]
    [InlineData("DROP USER reader", "Script 'middle' cannot create, alter or drop a user.")]
    public async Task BuildAsync_ParseFailure_ShouldNameTheMiddleChange(string sql, string detail)
    {
        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
        {
            log.ChangeSet("start").Sql("SELECT 1");
            log.ChangeSet("middle").Sql(sql);
            log.ChangeSet("end").Sql("SELECT 2");
        }));

        // Assert
        error.Message.ShouldContain("The change log failed on an empty database before anything was changed. " +
            "Check the SQL and its prerequisites. " + detail, Case.Sensitive);
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should rehearse with application functions, types, casts and collation only when work is pending")]
    public async Task BuildAsync_ApplicationDefinitions_ShouldWorkInBothEnginesAndSkipOnRestart()
    {
        // Arrange
        int calls = 0;
        SqlDatabaseEngineBuilder Declare()
        {
            var builder = Builder();
            builder.Types.Add(SqlType.CreateDomain("app_number", SqlType.Integer));
            builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
                static value => value ? 41 : 0, SqlCastContext.Explicit));
            builder.Functions.Add(SqlScalarFunction.Create("app_increment", (int value) => { calls++; return value + 1; }));
            return builder.AddDatabase("app", db =>
            {
                db.DefaultCollation = Collation.CaseInsensitive;
                db.ChangeLog(log => log.ChangeSet("scores").Sql("""
                    CREATE TABLE scores (Name TEXT, Score app_number);
                    INSERT INTO scores (Name) VALUES ('Ada');
                    UPDATE scores SET Score = app_increment(CAST(TRUE AS INT)) WHERE Name = 'ada';
                    """));
            });
        }

        // Act
        await using (var applied = await Declare().BuildAsync(CancellationToken.None)) { calls.ShouldBe(2); }
        await using var restarted = await Declare().BuildAsync(CancellationToken.None);

        // Assert
        calls.ShouldBe(2);
        (await ValuesAsync(restarted, "SELECT Score FROM scores")).ShouldBe([42]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should leave no receipts when cancelled before the supplier runs")]
    public async Task BuildAsync_CancelBeforeSupplier_ShouldLeaveNoReceipt()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Scripts((_, _, _) =>
            {
                cancellation.Cancel();
                return new([new SqlScript("earlier", "CREATE TABLE earlier (Id INT)")]);
            });
            db.ChangeLog(log => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)"));
        });

        // Act
        var error = await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(cancellation.Token));

        // Assert
        error.CancellationToken.ShouldBe(cancellation.Token);
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should stop rehearsal on cancellation before any real script runs")]
    public async Task BuildAsync_CancelInRehearsal_ShouldStopBeforeTheNextChangeSet()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        var builder = Builder();
        builder.Functions.Add(SqlScalarFunction.Create("stop_build", (int value) =>
        {
            calls++;
            cancellation.Cancel();
            return value;
        }));
        builder.AddDatabase("app", db => db.ChangeLog(log =>
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT); INSERT INTO items VALUES (stop_build(1))");
            log.ChangeSet("more").Sql("INSERT INTO items VALUES (stop_build(2))");
        }));

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(cancellation.Token));

        // Assert
        calls.ShouldBe(1);
        await CheckUntouchedAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should keep the first change when cancelled between change sets")]
    public async Task BuildAsync_CancelBetweenChangeSets_ShouldKeepOnlyTheFirstRow()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        using var interrupt = new CancelAfterScript("cl1.1.apply.items", cancellation);
        static void Declare(SqlChangeLogBuilder log)
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
            log.ChangeSet("more").Sql("INSERT INTO items VALUES (42)");
        }

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() => ApplyAsync(Declare, token: cancellation.Token));

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        await using (var reopened = await Builder().BuildAsync(CancellationToken.None))
        {
            (await ValuesAsync(reopened, "SELECT id FROM dbo.__cohesion_changes")).ShouldBe(["items"]);
            (await ValuesAsync(reopened, "SELECT Id FROM items")).ShouldBeEmpty();
        }
        await using var resumed = await ApplyAsync(Declare);
        (await ValuesAsync(resumed, "SELECT Id FROM items")).ShouldBe([42]);
    }

    private async Task CheckUntouchedAsync(CancellationToken cancellationToken = default)
    {
        int count = -1;
        await using var reopened = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            count = receipts.Count;
            return new([]);
        })).BuildAsync(cancellationToken);
        count.ShouldBe(0);
        (await ValuesAsync(reopened, tables)).ShouldBeEmpty();
    }
}

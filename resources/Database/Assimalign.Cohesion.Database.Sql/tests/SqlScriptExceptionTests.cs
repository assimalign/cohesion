using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlScriptExceptionTests
{
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - BuildAsync: Should name a static script refused before execution")]
    [InlineData("BEGIN", "CS03203")]
    [InlineData("DROP USER reader", "CS03204")]
    [InlineData("CREATE TABLE (", null)]
    public async Task BuildAsync_InvalidStaticScript_ShouldNameScript(string sql, string? code)
    {
        // Arrange
        var builder = Builder("SELECT 1; " + sql);

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        if (code is null)
        {
            var cause = failure.InnerException.ShouldBeOfType<DatabaseParseException>();
            failure.Message.ShouldBe($"Database 'app' could not parse script '001'. {cause.Message}");
            failure.Diagnostics[0].ShouldBeSameAs(cause.Diagnostics[0]);
        }
        else
        {
            failure.Message.ShouldContain("Script '001'", Case.Sensitive);
            var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe(code);
            diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
            diagnostic.Start.ShouldNotBeNull();
            diagnostic.End.ShouldNotBeNull();
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - BuildAsync: Should retain the planning diagnostic and location of a failed statement")]
    public async Task BuildAsync_FailedStatement_ShouldKeepStatementDiagnostics()
    {
        // Arrange
        var builder = Builder("CREATE TABLE items (id INT); INSERT INTO missing_items VALUES (1);");

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        failure.Message.ShouldContain("Script '001', statement 2 failed.", Case.Sensitive);
        failure.InnerException.ShouldBeOfType<SqlPlanningException>();
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Message.ShouldNotBeNull().ShouldContain("missing_items");
        diagnostic.Start.ShouldNotBeNull();
        diagnostic.End.ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - A wrapped index collision retains its script position, diagnostics and cause")]
    public async Task BuildAsync_IndexCollision_ShouldKeepStatementDiagnostics()
    {
        // Arrange
        var builder = Builder("CREATE INDEX ix ON typed_rows (Id); CREATE INDEX ix ON typed_rows (Id);");

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync());

        // Assert
        failure.Message.ShouldContain("Script '001', statement 2 failed.", Case.Sensitive);
        var cause = failure.InnerException.ShouldBeAssignableTo<DatabaseException>().ShouldNotBeNull();
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.ShouldBeSameAs(cause.Diagnostics.ShouldHaveSingleItem());
        diagnostic.Code.ShouldBe("CS03204");
        diagnostic.Start.ShouldNotBeNull();
        diagnostic.End.ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - BuildAsync: Should name the failed statement and retain the constraint violation")]
    public async Task BuildAsync_ConstraintFailure_ShouldKeepViolationAsCause()
    {
        // Arrange
        var builder = Builder("CREATE TABLE items (id INT, CONSTRAINT ck CHECK (id > 0)); INSERT INTO items VALUES (-1);");

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        failure.Message.ShouldContain("Script '001', statement 2 failed.", Case.Sensitive);
        failure.InnerException.ShouldBeOfType<SqlConstraintViolationException>().ConstraintName.ShouldBe("ck");
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03038");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - BuildAsync: Should identify the change set and statement that failed on existing data")]
    [InlineData("UPDATE T SET N = 10 / (Id - 1)", "CS02001", typeof(SqlEvaluationException))]
    [InlineData("UPDATE T SET N = CAST(Name AS INT)", "CS02022", typeof(SqlEvaluationException))]
    [InlineData("ALTER TABLE T ADD CONSTRAINT short CHECK (Id < 2)", "CS03038", typeof(SqlConstraintViolationException))]
    [InlineData("UPDATE T SET N = (SELECT Id FROM T)", "CS02046", typeof(SqlExecutionException))]
    [InlineData("ALTER TABLE T ADD CONSTRAINT parent FOREIGN KEY (Id) REFERENCES P (Id)", "CS03039", typeof(SqlConstraintViolationException))]
    public async Task BuildAsync_ChangeSetFailsOnData_ShouldIdentifyStatement(string sql, string code, Type causeType)
    {
        // Arrange
        static void Tables(SqlChangeLogBuilder log) => log.ChangeSet("tables").Sql(
            "CREATE TABLE P (Id INT PRIMARY KEY); CREATE TABLE T (Id INT PRIMARY KEY, Name TEXT)");
        var storage = new CrashCaptureSqlStorageStrategy();
        var initial = SqlDatabaseEngine.CreateBuilder("scripts");
        initial.Options.StorageStrategy = storage;
        initial.AddDatabase("app", db => db.ChangeLog(Tables).Script("seed", "INSERT INTO T VALUES (1, 'a'), (2, 'b')"));
        await using (var seed = await initial.BuildAsync(CancellationToken.None)) { }
        var builder = SqlDatabaseEngine.CreateBuilder("scripts");
        builder.Options.StorageStrategy = storage.CaptureDurableImages();
        builder.AddDatabase("app", db => db.ChangeLog(log =>
        {
            Tables(log);
            log.ChangeSet("strict").Sql("ALTER TABLE T ADD COLUMN N INT; " + sql);
        }));

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        var cause = failure.InnerException.ShouldBeAssignableTo<DatabaseException>();
        cause.ShouldBeOfType(causeType);
        failure.Message.ShouldBe($"{code}: Script 'cl1.2.apply.strict', statement 2 failed. {cause.Message}");
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.ShouldBeSameAs(cause.Diagnostics.ShouldHaveSingleItem());
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - BuildAsync: Should wrap an ownership or plain database refusal from a statement")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsync_StatementRefused_ShouldKeepCause(bool locked)
    {
        // Arrange
        DatabaseException reported = locked
            ? new DatabaseObjectLockedException("typed_rows", "app", "ALTER TABLE")
            : new DatabaseException("Refused.", [new Diagnostic { Code = "CS03056", Message = "Refused.", Severity = DiagnosticSeverity.Error }]);

        // Act
        var failure = await FailInsertAsync(reported, CancellationToken.None);

        // Assert
        var script = failure.ShouldBeOfType<SqlScriptException>();
        script.Message.ShouldContain("Script '001', statement 1 failed.", Case.Sensitive);
        script.Diagnostics[0].Code.ShouldBe(reported.Diagnostics[0].Code);
        script.InnerException.ShouldBeOfType(reported.GetType());
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - BuildAsync: Should keep engine failures separate from statement failures")]
    [InlineData("CS04005")]
    [InlineData("CS05043")]
    [InlineData("CS06059")]
    [InlineData("CK05005")]
    public async Task BuildAsync_EngineFailure_ShouldKeepExecutionException(string code)
    {
        // Arrange
        DatabaseException reported = code switch
        {
            "CS04005" => new DatabaseTransactionAbortedException("Aborted.",
                [new Diagnostic { Code = code, Message = "Aborted.", Severity = DiagnosticSeverity.Error }]),
            "CS05043" => SqlTimeoutException.Statement(new OperationCanceledException(), null),
            "CS06059" => new SqlCatalogException(code, "Damaged catalog."),
            _ => new SqlExecutionException(code, "Temporary I/O failed."),
        };

        // Act
        var failure = await FailInsertAsync(reported, CancellationToken.None);

        // Assert
        failure.ShouldBeOfType(reported.GetType());
        failure.Diagnostics[0].Code.ShouldBe(code);
    }

    private static async Task<DatabaseException> FailInsertAsync(DatabaseException failure, CancellationToken cancellationToken = default)
    {
        var builder = Builder("INSERT INTO typed_rows VALUES (1)");
        SqlPlanExecutor.AfterInsertApplied = () => throw failure;
        try { return await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(cancellationToken)); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Script execution preserves the reported storage or corruption failure")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsync_StorageFailure_ShouldKeepExecutionException(bool corrupt)
    {
        // Arrange
        var builder = Builder("INSERT INTO typed_rows VALUES (1)");
        DatabaseException reported = corrupt
            ? DatabaseCorruptionException.Create("app", new StorageCorruptionException((PageId)42, "Damaged page."))
            : new DatabaseException("Write failed.", [new Diagnostic
                { Code = "CS06041", Message = "Write failed.", Severity = DiagnosticSeverity.Error }], new StorageIOException("Write failed."));
        SqlPlanExecutor.AfterInsertApplied = () => throw reported;

        // Act
        DatabaseException failure;
        try { failure = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync()); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        failure.ShouldBeSameAs(reported);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Cancellation during a script keeps its cancellation exception")]
    public async Task BuildAsync_CanceledScript_ShouldKeepCancellation()
    {
        // Arrange
        var builder = Builder("INSERT INTO typed_rows VALUES (1)");
        using var canceled = new CancellationTokenSource();
        SqlPlanExecutor.AfterInsertApplied = () => { canceled.Cancel(); canceled.Token.ThrowIfCancellationRequested(); };

        // Act
        OperationCanceledException failure;
        try { failure = await Should.ThrowAsync<OperationCanceledException>(async () => await builder.BuildAsync(canceled.Token)); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        failure.CancellationToken.ShouldBe(canceled.Token);
    }

    private static SqlDatabaseEngineBuilder Builder(string sql)
        => SqlDatabaseEngine.CreateBuilder("scripts").AddDatabase("app", database =>
        {
            database.Script("000", "CREATE TABLE typed_rows (Id INT PRIMARY KEY)");
            database.Script("001", sql);
        });
}

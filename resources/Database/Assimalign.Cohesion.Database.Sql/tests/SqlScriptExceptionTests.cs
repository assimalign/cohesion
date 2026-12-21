using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlScriptExceptionTests
{
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - A failed script statement retains the execution diagnostic and location")]
    public async Task BuildAsync_FailedStatement_ShouldKeepStatementDiagnostics()
    {
        // Arrange
        var builder = Builder("CREATE TABLE items (id INT); INSERT INTO missing_items VALUES (1);");

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync());

        // Assert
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

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Declared scripts retain the constraint violation")]
    public async Task BuildAsync_ConstraintFailure_ShouldKeepViolation()
    {
        // Arrange
        var builder = Builder("CREATE TABLE items (id INT, CONSTRAINT ck CHECK (id > 0)); INSERT INTO items VALUES (-1);");

        // Act
        var failure = await Should.ThrowAsync<SqlConstraintViolationException>(async () => await builder.BuildAsync());

        // Assert
        failure.ConstraintName.ShouldBe("ck");
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03038");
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

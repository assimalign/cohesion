using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSetConstraintsTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - SET CONSTRAINTS validates only selected keys and changes modes atomically")]
    [InlineData("ALL")]
    [InlineData("fk_a, dbo.fk_b")]
    [InlineData("dbo.fk_a, fk_b, fk_a")]
    public async Task ExecuteAsync_ImmediateWithPendingViolation_ShouldPreserveModesUntilValid(string names)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-named-set", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(a INT,b INT,CONSTRAINT fk_a FOREIGN KEY(a) REFERENCES p(id) DEFERRABLE," +
            "CONSTRAINT fk_b FOREIGN KEY(b) REFERENCES p(id) DEFERRABLE)", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("SET CONSTRAINTS " + names + " DEFERRED", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES (1,2)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1)", cancellationToken: token);

        // Act
        var error = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("SET CONSTRAINTS " + names + " IMMEDIATE", cancellationToken: token));
        error.ConstraintName.ShouldBe("fk_b");
        await session.ExecuteAsync("INSERT INTO c VALUES (3,4)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES (2),(3),(4)", cancellationToken: token);
        await session.ExecuteAsync("SET CONSTRAINTS fk_a IMMEDIATE", cancellationToken: token);

        // Assert
        var first = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("INSERT INTO c VALUES (99,5)", cancellationToken: token));
        first.ConstraintName.ShouldBe("fk_a");
        await session.ExecuteAsync("INSERT INTO c VALUES (1,5)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(5)", cancellationToken: token);
        await session.ExecuteAsync("SET CONSTRAINTS " + names + " IMMEDIATE", cancellationToken: token);
        transaction.PendingForeignKeyCount.ShouldBe(0);
        var second = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("INSERT INTO c VALUES (1,6)", cancellationToken: token));
        second.ConstraintName.ShouldBe("fk_b");
        await transaction.CommitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A constraint name selects all matching tables in its schema")]
    [InlineData("shared_fk")]
    [InlineData("dbo.shared_fk")]
    public async Task ExecuteAsync_RepeatedConstraintName_ShouldSelectSchemaMatches(string name)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-schema-set", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE SCHEMA other", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        foreach (string table in new[] { "a", "b", "other.a" })
        {
            await session.ExecuteAsync("CREATE TABLE " + table +
                "(k INT,CONSTRAINT shared_fk FOREIGN KEY(k) REFERENCES dbo.p(id) DEFERRABLE)", cancellationToken: token);
        }
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        await session.ExecuteAsync("SET CONSTRAINTS " + name + " DEFERRED", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO a VALUES(1)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO b VALUES(1)", cancellationToken: token);

        // Assert
        transaction.PendingForeignKeyCount.ShouldBe(2);
        var immediate = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("INSERT INTO other.a VALUES(2)", cancellationToken: token));
        immediate.ConstraintName.ShouldBe("shared_fk");
        await session.ExecuteAsync("SET CONSTRAINTS other.shared_fk DEFERRED", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO other.a VALUES(2)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES(1),(2)", cancellationToken: token);
        await transaction.CommitAsync(token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Invalid SET CONSTRAINTS names report a coded condition and preserve other modes")]
    [InlineData("fk_strict", "CS03406")]
    [InlineData("positive", "CS03406")]
    [InlineData("absent", "CS01052")]
    [InlineData("dbo.absent", "CS01052")]
    public async Task ExecuteAsync_InvalidDeferredName_ShouldLeaveValidConstraintImmediate(string name, string code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-invalid-set", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(a INT,b INT,CONSTRAINT fk_a FOREIGN KEY(a) REFERENCES p(id) DEFERRABLE, " +
            "CONSTRAINT fk_strict FOREIGN KEY(b) REFERENCES p(id), CONSTRAINT positive CHECK (a>0))", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("SET CONSTRAINTS fk_a," + name + " DEFERRED", cancellationToken: token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        var unchanged = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("INSERT INTO c VALUES(1,NULL)", cancellationToken: token));
        unchanged.ConstraintName.ShouldBe("fk_a");
        await session.ExecuteAsync("SET CONSTRAINTS fk_strict IMMEDIATE", cancellationToken: token);
        await session.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED", cancellationToken: token);
        var strict = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("INSERT INTO c VALUES(1,1)", cancellationToken: token));
        strict.ConstraintName.ShouldBe("fk_strict");
        await transaction.CommitAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SET CONSTRAINTS outside a transaction warns and sets no session default")]
    public async Task ExecuteAsync_OutsideTransaction_ShouldLeaveNextTransactionImmediate()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-outside-set", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(k INT, CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(id) DEFERRABLE)", cancellationToken: token);

        // Act
        var result = await session.ExecuteAsync("SET CONSTRAINTS ALL DEFERRED", cancellationToken: token);

        // Assert
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04076");
        session.CurrentTransaction.ShouldBeNull();
        await using var transaction = await session.BeginTransactionAsync(token);
        var immediate = await SqlConstraintAssertions.ThrowAsync(async () =>
            await session.ExecuteAsync("INSERT INTO c VALUES(1)", cancellationToken: token));
        immediate.ConstraintName.ShouldBe("fk_target");
        await transaction.CommitAsync(token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - ADD CONSTRAINT checks existing rows immediately with an initially deferred declaration")]
    public async Task ExecuteAsync_AddDeferredConstraintOnExistingOrphan_ShouldRefuseImmediately()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("fk-check-ddl", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c(k INT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES(2)", cancellationToken: token);
        const string add = "ALTER TABLE c ADD CONSTRAINT fk_new FOREIGN KEY(k) REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED";

        // Act
        var error = await SqlConstraintAssertions.ThrowAsync(async () => await session.ExecuteAsync(add, cancellationToken: token));

        // Assert
        error.ConstraintName.ShouldBe("fk_new");
        await session.ExecuteAsync("INSERT INTO p VALUES(2)", cancellationToken: token);
        await session.ExecuteAsync(add, cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("INSERT INTO c VALUES(3)", cancellationToken: token);
        var invalid = await SqlConstraintAssertions.ThrowAsync(async () => await transaction.CommitAsync(token));
        invalid.ConstraintName.ShouldBe("fk_new");
    }
}

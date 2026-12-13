using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A function replacement must preserve the entries in each dependent partial index.
/// </summary>
public sealed class SqlFunctionIndexTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Function replacement should refuse adding or removing a row through a partial predicate")]
    [InlineData("p >= 0", "eligible(n)")]
    [InlineData("p > 1", "eligible(n)")]
    [InlineData("p >= 0", "via_wrapper(n)")]
    [InlineData("p > 1", "via_wrapper(n)")]
    public async Task ExecuteAsync_ReplacementChangesMembership_ShouldKeepOriginalUniqueIndex(string body, string predicate)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE scores(k INT,n INT)");
        await ExecuteAsync(session, "INSERT INTO scores VALUES(10,0),(10,1)");
        await ExecuteAsync(session, "CREATE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN p > 0");
        await ExecuteAsync(session, "CREATE FUNCTION via_wrapper(p INT) RETURNS BOOLEAN IMMUTABLE RETURN eligible(p)");
        await ExecuteAsync(session, $"CREATE UNIQUE INDEX scores_uq ON scores(k) WHERE {predicate}");
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session,
            $"CREATE OR REPLACE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN {body}"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03308");
        failure.Message.ShouldContain("scores_uq");
        database.Catalog.DdlGeneration.ShouldBe(generation);
        (await RowsAsync(session, "SELECT eligible(0),via_wrapper(1)")).ShouldBe([[false,true]]);
        await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO scores VALUES(10,1)"));
        await ExecuteAsync(session, "INSERT INTO scores VALUES(10,0)");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A replacement should check the stored overload and every live row outside the index")]
    public async Task ExecuteAsync_LaterOverload_ShouldPreservePredicateIdentity()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE scores(k INT,n INT)");
        await ExecuteAsync(session, "INSERT INTO scores VALUES(10,1)");
        await ExecuteAsync(session, "CREATE FUNCTION eligible(p BIGINT) RETURNS BOOLEAN IMMUTABLE RETURN p > 1");
        await ExecuteAsync(session, "CREATE INDEX scores_ix ON scores(k) WHERE eligible(n)");
        await ExecuteAsync(session, "CREATE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN TRUE");
        const string replacement = "CREATE OR REPLACE FUNCTION eligible(p BIGINT) RETURNS BOOLEAN IMMUTABLE RETURN p >= 1";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, replacement));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03308");
        await ExecuteAsync(session, "DELETE FROM scores");
        await ExecuteAsync(session, replacement);
        (await RowsAsync(session, "SELECT eligible(CAST(1 AS BIGINT))")).ShouldBe([[true]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Equivalent live membership should allow a new predicate body and affect future writes")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ExistingMembershipUnchanged_ShouldUseNewPredicateForWrites(bool explicitTransaction)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE scores(k INT,n INT)");
        await ExecuteAsync(session, "INSERT INTO scores VALUES(10,NULL),(10,2),(10,-1)");
        await ExecuteAsync(session, "CREATE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN p > 0");
        await ExecuteAsync(session, "CREATE UNIQUE INDEX scores_uq ON scores(k) WHERE eligible(n)");

        // Act
        if (explicitTransaction) { await ExecuteAsync(session, "BEGIN"); }
        await ExecuteAsync(session, "CREATE OR REPLACE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN COALESCE(p,0) >= 2");
        if (explicitTransaction) { await ExecuteAsync(session, "COMMIT"); }

        // Assert
        (await RowsAsync(session, "SELECT eligible(1),eligible(NULL)")).ShouldBe([[false,false]]);
        await ExecuteAsync(session, "INSERT INTO scores VALUES(10,1)");
        await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(session, "INSERT INTO scores VALUES(10,3)"));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A writer should prevent replacement from validating an undecided partial index entry")]
    public async Task ExecuteAsync_PendingWriter_ShouldRefuseUntilItsRowIsDecided()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var editor = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(writer, "CREATE TABLE scores(n INT)");
        await ExecuteAsync(writer, "CREATE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN p > 0");
        await ExecuteAsync(writer, "CREATE INDEX scores_ix ON scores(n) WHERE eligible(n)");
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, "INSERT INTO scores VALUES(0)");
        const string replacement = "CREATE OR REPLACE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN p >= 0";

        // Act
        var busy = await Should.ThrowAsync<DatabaseException>(() =>
            editor.ExecuteAsync(replacement, cancellationToken: timeout.Token).AsTask());

        // Assert
        busy.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04064");
        await ExecuteAsync(writer, "COMMIT");
        var changed = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(editor, replacement));
        changed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03308");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A writer planned before replacement should never insert using a stale partial predicate")]
    public async Task ExecuteAsync_ReplacedWhileReadingInsertSource_ShouldRefuseStaleIndexMaintenance()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var resume = new ManualResetEventSlim();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = SqlDatabaseEngine.CreateBuilder("index-publication");
        builder.Functions.Add(SqlScalarFunction.Create("pause_source", (int n) =>
        {
            reading.TrySetResult();
            resume.Wait(timeout.Token);
            return n;
        }));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await using var editor = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(editor, "CREATE TABLE incoming(n INT)");
        await ExecuteAsync(editor, "INSERT INTO incoming VALUES(0)");
        await ExecuteAsync(editor, "CREATE TABLE scores(k INT,n INT)");
        await ExecuteAsync(editor, "CREATE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN p > 0");
        await ExecuteAsync(editor, "CREATE UNIQUE INDEX scores_uq ON scores(k) WHERE eligible(n)");

        // Act
        var inserting = Task.Run(() => writer.ExecuteAsync("INSERT INTO scores SELECT 10,pause_source(n) FROM incoming",
            cancellationToken: timeout.Token).AsTask(), timeout.Token);
        try
        {
            await Task.WhenAny(reading.Task, inserting).WaitAsync(timeout.Token);
            if (inserting.IsCompleted) { await inserting; }
            reading.Task.IsCompleted.ShouldBeTrue();
            await editor.ExecuteAsync("CREATE OR REPLACE FUNCTION eligible(p INT) RETURNS BOOLEAN IMMUTABLE RETURN p >= 0",
                cancellationToken: timeout.Token);
        }
        finally { resume.Set(); }

        // Assert
        var failure = await Should.ThrowAsync<DatabaseException>(() => inserting.WaitAsync(timeout.Token));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04064");
        (await RowsAsync(writer, "SELECT k FROM scores")).ShouldBeEmpty();
        await ExecuteAsync(writer, "INSERT INTO scores VALUES(10,0)");
        await SqlConstraintAssertions.ThrowAsync(() => ExecuteAsync(writer, "INSERT INTO scores VALUES(10,1)"));
    }
}

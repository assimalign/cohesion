using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDefinitionImageTests
{
    private const string call = "SELECT fetch_value()";
    private const string rename = "ALTER TABLE readings RENAME TO moved";
    private const string renameColumn = "ALTER TABLE readings RENAME COLUMN g TO computed";
    private const string replace = "CREATE OR REPLACE FUNCTION fetch_value() RETURNS INT STABLE RETURN (SELECT g+1 FROM readings)";
    private const string catalog = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME IN ('readings','moved')";

    private static async Task SeedAsync(SqlDatabaseSession session, bool pause = false)
    {
        await session.ExecuteAsync("CREATE TABLE readings(v INT, g INT GENERATED ALWAYS AS (v+1) VIRTUAL)");
        await session.ExecuteAsync("INSERT INTO readings(v) VALUES(6)");
        string expression = pause ? "(SELECT gate(g) FROM readings)" : "(SELECT g FROM readings)";
        await session.ExecuteAsync("CREATE FUNCTION fetch_value() RETURNS INT STABLE RETURN " + expression);
        await session.ExecuteAsync("CREATE VIEW answers AS SELECT fetch_value() AS answer");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A published rename supplies new bodies before the DDL returns")]
    public async Task ExecuteAsync_RenamePublished_ShouldUseNewDefinitions()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var resume = new ManualResetEventSlim();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = SqlDatabaseEngine.Create("rename-published", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer);
        await writer.ExecuteAsync("CREATE TABLE dest(n INT)");
        SqlPlanExecutor.AfterSelfCommit = () => { if (published.TrySetResult()) { resume.Wait(timeout.Token); } };
        var changing = DedicatedTestTask.Run(() => writer.ExecuteAsync(renameColumn, cancellationToken: timeout.Token).AsTask(), timeout.Token);
        try
        {
            await published.Task.WaitAsync(timeout.Token);

            // Act
            var explained = await RowsAsync(reader, "EXPLAIN ANALYZE SELECT fetch_value()");
            var direct = await RowsAsync(reader, call);
            var view = await RowsAsync(reader, "SELECT answer FROM answers");
            await reader.ExecuteAsync("INSERT INTO dest SELECT fetch_value()", cancellationToken: timeout.Token);
            await reader.ExecuteAsync("CREATE TABLE copied AS SELECT fetch_value() AS n", cancellationToken: timeout.Token);

            // Assert
            changing.IsCompleted.ShouldBeFalse();
            explained.ShouldNotBeEmpty();
            direct.ShouldBe([[7]]);
            view.ShouldBe([[7]]);
            (await RowsAsync(reader, "SELECT n FROM dest")).ShouldBe([[7]]);
            (await RowsAsync(reader, "SELECT n FROM copied")).ShouldBe([[7]]);
        }
        finally
        {
            SqlPlanExecutor.AfterSelfCommit = null;
            resume.Set();
            await changing;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Function bodies and names belong to one statement image")]
    [InlineData(rename, false)]
    [InlineData(renameColumn, false)]
    [InlineData(replace, false)]
    [InlineData("twice", false)]
    [InlineData(rename, true)]
    [InlineData(renameColumn, true)]
    [InlineData(replace, true)]
    [InlineData("twice", true)]
    public async Task ExecuteAsync_ReaderHeldAcrossPublication_ShouldUseOriginalNames(string change, bool inBody)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var resume = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Pause() { if (held.TrySetResult()) { resume.Wait(timeout.Token); } }
        var builder = SqlDatabaseEngine.CreateBuilder("retired-functions");
        builder.Functions.Add(SqlScalarFunction.Create("gate", (int n) => { Pause(); return n; }, SqlFunctionVolatility.Stable));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer, inBody);
        const string original = "SELECT fetch_value(),g FROM readings";
        if (!inBody) { SqlQueryExecutor.BeforePlan = _ => Pause(); }
        var reading = DedicatedTestTask.Run(() => RowsAsync(reader, original), timeout.Token);

        // Act
        try
        {
            await Task.WhenAny(held.Task, reading).WaitAsync(timeout.Token);
            if (reading.IsCompleted) { await reading; }
            held.Task.IsCompleted.ShouldBeTrue();
            SqlQueryExecutor.BeforePlan = null;
            if (change == "twice") { await writer.ExecuteAsync(renameColumn, cancellationToken: timeout.Token); }
            await writer.ExecuteAsync(change == "twice" ? rename : change, cancellationToken: timeout.Token);
        }
        finally
        {
            SqlQueryExecutor.BeforePlan = null;
            resume.Set();
        }

        // Assert
        (await reading).ShouldBe([[7, 7]]);
        string column = change is renameColumn or "twice" ? "computed" : "g";
        string table = change is rename or "twice" ? "moved" : "readings";
        (await RowsAsync(reader, $"SELECT fetch_value(),{column} FROM {table}")).ShouldBe([[change == replace ? 8 : 7, 7]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Function queries follow a rename independently of system relations")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task ExecuteAsync_TransactionAcrossRename_ShouldResolveFunctionsAgainstCurrentNames(IsolationLevel isolation)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("transaction-image", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer);
        await using var transaction = await reader.BeginTransactionAsync(isolation);
        (await RowsAsync(reader, call)).ShouldBe([[7]]);

        // Act
        await writer.ExecuteAsync(rename);

        // Assert
        (await RowsAsync(reader, "SELECT fetch_value(),g FROM moved")).ShouldBe([[7, 7]]);
        (await RowsAsync(reader, catalog)).ShouldBe([[isolation == IsolationLevel.Snapshot ? "readings" : "moved"]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Refresh preserves the state that must receive the first retirement")]
    public async Task RefreshDefinitions_PreparedState_ShouldLearnOfItsRetirement()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("refresh-image", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await SeedAsync(writer);
        var bindings = database.Definitions.ForStatement();
        var image = database.Catalog.CaptureSnapshot();

        // Act
        database.Definitions.RefreshDefinitions(CancellationToken.None);
        await writer.ExecuteAsync(renameColumn);
        await writer.ExecuteAsync(rename);

        // Assert
        bindings.RetiredImage.ShouldBeSameAs(image);
        database.Definitions.ForStatement().RetiredImage.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A staged function refuses the next statement after a change without the lease retires its base")]
    public async Task ExecuteAsync_StagedReplacementRetired_ShouldReportCommitConflict()
    {
        // Arrange: other SQL DDL waits for the staged transaction, so the catalog changes below
        // are written directly, without the definition lease.
        await using var engine = SqlDatabaseEngine.Create("staged-image", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await SeedAsync(writer);
        await writer.ExecuteAsync("CREATE FUNCTION spare() RETURNS INT RETURN 1");
        await using var transaction = await reader.BeginTransactionAsync();
        await reader.ExecuteAsync(replace);
        await database.Catalog.CreateSchemaAsync(new SqlCatalogNamespace("unrelated"), CancellationToken.None);
        (await RowsAsync(reader, call)).ShouldBe([[8]]);

        // Act
        var spare = database.Catalog.Functions.Single(function => string.Equals(function.Name, "spare", StringComparison.OrdinalIgnoreCase));
        await database.Catalog.ReplaceFunctionAsync(spare, SqlFunctionPublicationTests.WithBody(spare, "2"), null,
            static () => { }, CancellationToken.None);
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(reader, call));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04064");
        failure.Message.ShouldBe(ErrorMessages.FunctionReplacementConflict);
        await transaction.RollbackAsync();
        (await RowsAsync(reader, call)).ShouldBe([[7]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Four readers keep calling a function across 200 renames")]
    public async Task ExecuteAsync_ConcurrentRenames_ShouldKeepEveryCallBound()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("rename-reads", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await SeedAsync(writer);
        using var round = new Barrier(5);
        async Task ReadAsync()
        {
            await using var reader = await database.CreateSessionAsync();
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    round.SignalAndWait(timeout.Token);
                    (await RowsAsync(reader, call)).ShouldBe([[7]]);
                }
            }
            finally { round.RemoveParticipant(); }
        }
        var readers = Enumerable.Range(0, 4).Select(_ => DedicatedTestTask.Run(ReadAsync, timeout.Token)).ToArray();

        // Act
        for (int i = 0; i < 200; i++)
        {
            round.SignalAndWait(timeout.Token);
            await writer.ExecuteAsync(i % 2 == 0 ? rename : "ALTER TABLE moved RENAME TO readings", cancellationToken: timeout.Token);
        }

        // Assert
        await Task.WhenAll(readers);
        (await RowsAsync(writer, call)).ShouldBe([[7]]);
    }
}

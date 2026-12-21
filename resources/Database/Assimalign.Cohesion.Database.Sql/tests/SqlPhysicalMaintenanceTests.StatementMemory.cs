using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    private const long integrationSmallBudget = 128 * 1024;
    private const long integrationLargeBudget = 32 * 1024 * 1024;
    private const int integrationRows = 8192;

    [Fact(DisplayName = "Cohesion Test [Sql] - Declared CTAS still refuses CS05067 online and the next Build resumes that statement (#1778, #1762)")]
    public async Task ProvisionAsync_DeclaredCtasOverBudget_ShouldStayOnlineAndResumeOnLargerBuild()
    {
        // Arrange: run the declaration's normal provisioning entry on a live engine so its
        // availability after refusal can be observed before Build's cleanup closes it.
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        const string script = "CREATE TABLE script_marker (Value INT); INSERT INTO script_marker VALUES (1); " +
            "CREATE TABLE copied AS SELECT Payload FROM items ORDER BY Payload; INSERT INTO script_marker VALUES (2);";
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = Builder(storage);
        builder.Options.StatementMemoryBudget = integrationSmallBudget;
        CrashCaptureSqlStorageStrategy crash;
        await using (var engine = await builder.BuildAsync(guard.Token))
        {
            var database = await engine.CreateDatabaseAsync("typed", guard.Token);
            await ExecuteOwnedDdlAsync(database, guard.Token,
                "CREATE TABLE items (Value BIGINT NOT NULL, Payload TEXT NOT NULL)");
            SeedRaw(database, [1L, new string('x', 256)], integrationRows);
            await ExecuteOwnedDdlAsync(database, guard.Token, "CREATE INDEX ix_value ON items(Value)");
            var declaration = new SqlDatabaseBuilder(SqlDatabaseEngine.CreateBuilder("script-declaration"), "typed");
            declaration.Script("001", script);
            var compiled = SqlDeclaredDatabase.Compile(declaration, engine.ParserOptions);

            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await compiled.ProvisionAsync(engine, guard.Token));

            // Assert: the prefix is durable and the refused CTAS has published no object.
            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS05067");
            database.IsOffline.ShouldBeFalse();
            database.Catalog.TryGetTable("dbo", "copied", out _).ShouldBeFalse();
            database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(2);
            await using var session = await database.CreateSessionAsync(guard.Token);
            (await RowsAsync(session, "SELECT Value FROM script_marker", guard.Token)).ShouldHaveSingleItem()[0].ShouldBe(1);
            crash = storage.CaptureDurableImages();
        }
        // The real Build entry refuses the same pending statement at the same budget.
        var refusedBuild = Builder(crash);
        refusedBuild.Options.StatementMemoryBudget = integrationSmallBudget;
        refusedBuild.AddDatabase("typed", declaration => declaration.Script("001", script));
        var buildFailure = await Should.ThrowAsync<DatabaseException>(async () => await refusedBuild.BuildAsync(guard.Token));
        buildFailure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS05067");
        var resumed = Builder(crash.CaptureDurableImages());
        resumed.Options.StatementMemoryBudget = integrationLargeBudget;
        resumed.AddDatabase("typed", declaration => declaration.Script("001", script));
        await using var restarted = await resumed.BuildAsync(guard.Token);
        var recovered = await restarted.OpenDatabaseAsync("typed", guard.Token);
        recovered.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(4);
        recovered.IsOffline.ShouldBeFalse();
        await using var reader = await recovered.CreateSessionAsync(guard.Token);
        (await RowsAsync(reader, "SELECT Value FROM script_marker ORDER BY Value", guard.Token)).Select(row => row[0]).ShouldBe([1, 2]);
        (await RowsAsync(reader, "SELECT COUNT(*) FROM copied", guard.Token)).ShouldHaveSingleItem()[0].ShouldBe((long)integrationRows);
        reader.LastStatementMetrics.ShouldNotBeNull().HashMemoryBytes.ShouldBe(0);
    }
}

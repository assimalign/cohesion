using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlFunctionPublicationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Function identities preserve domains within a storage signature")]
    public async Task ExecuteAsync_ReplacementChangesDomain_ShouldRefuseOnlyThatSignature()
    {
        await using var engine = SqlDatabaseEngine.Create("function-domains", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE DOMAIN positive_id AS INT CHECK(VALUE > 0)");
        await ExecuteAsync(session, "CREATE FUNCTION identity_of(p positive_id) RETURNS INT IMMUTABLE RETURN p");

        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION identity_of(p INT) RETURNS INT RETURN p + 1", "CS03306");
        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION identity_of(p positive_id) RETURNS positive_id RETURN p", "CS03304");

        await ExecuteAsync(session, "CREATE OR REPLACE FUNCTION identity_of(p BIGINT) RETURNS BIGINT RETURN p + 2");
        database.Catalog.Functions.Count.ShouldBe(2);
        (await RowsAsync(session, "SELECT identity_of(1), identity_of(CAST(1 AS BIGINT))")).ShouldBe([[1, 3L]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Replacement keeps delimited input names case sensitive")]
    public async Task ExecuteAsync_ReplacementChangesQuotedCase_ShouldPreserveInputName()
    {
        await using var engine = SqlDatabaseEngine.Create("function-input-name", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION step_size(P INT) RETURNS INT RETURN p");
        await ExecuteAsync(session, "CREATE OR REPLACE FUNCTION step_size(p INT) RETURNS INT RETURN p + 1");
        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION step_size(\"P\" INT) RETURNS INT RETURN 0", "CS03305");
        (await RowsAsync(session, "SELECT step_size(1)")).ShouldBe([[2]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Relation reads bind at declaration and default to VOLATILE")]
    public async Task ExecuteAsync_QueryFunction_ShouldBindBeforePublication()
    {
        await using var engine = SqlDatabaseEngine.Create("function-early", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(k INT, v INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1, 5)");

        await RefuseAsync(session, "CREATE FUNCTION f(p INT) RETURNS INT IMMUTABLE RETURN (SELECT v FROM t WHERE k = p)", "CS03307");
        await RefuseAsync(session, "CREATE FUNCTION f(p INT) RETURNS INT RETURN (SELECT v FROM absent_table)", "CS01014");
        database.Catalog.Functions.ShouldBeEmpty();
        await ExecuteAsync(session, "CREATE FUNCTION f(p INT) RETURNS INT RETURN (SELECT v FROM t WHERE k = p)");
        database.Catalog.Functions.Single().Volatility.ShouldBe("VOLATILE");
        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN p INT DEFAULT 2");
        (await RowsAsync(session, "SELECT f(1), f(2)")).ShouldBe([[5, null]]);
        await ExecuteAsync(session, "TRUNCATE TABLE t");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1, 6, 2)");
        (await RowsAsync(session, "SELECT f(1)")).ShouldBe([[6]]);
        await RefuseAsync(session, "ALTER TABLE t DROP COLUMN v", "CS03302", "f");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A view chain cannot hide a weaker volatility promise")]
    public async Task ExecuteAsync_ViewChain_ShouldRefuseWeakerFunctionOrView()
    {
        await using var engine = SqlDatabaseEngine.Create("function-view-chain", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION base_value() RETURNS INT STABLE RETURN 1");
        await ExecuteAsync(session, "CREATE FUNCTION other_value() RETURNS INT VOLATILE RETURN 2");
        await ExecuteAsync(session, "CREATE VIEW v AS SELECT base_value() AS n");
        await ExecuteAsync(session, "CREATE VIEW outer_v AS SELECT n FROM v");
        await ExecuteAsync(session, "CREATE FUNCTION read_n() RETURNS INT STABLE RETURN (SELECT n FROM outer_v)");

        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION base_value() RETURNS INT VOLATILE RETURN 3", "CS03301");
        await RefuseAsync(session, "CREATE OR REPLACE VIEW v AS SELECT other_value() AS n", "CS03301");

        (await RowsAsync(session, "SELECT read_n()")).ShouldBe([[1]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Missing or weakened native calls in query bodies defer errors until use")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAsync_UnavailableQueryCall_ShouldKeepUnrelatedReadsWorking(bool weakened)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = SqlDatabaseEngine.CreateBuilder("function-native");
        builder.Options.StorageStrategy = storage;
        builder.Functions.Add(SqlScalarFunction.Create("app_inc", static (long n) => n + 1, SqlFunctionVolatility.Immutable));
        await using (var first = await builder.BuildAsync(CancellationToken.None))
        {
            var database = await first.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE TABLE t(id BIGINT)");
            await ExecuteAsync(session, "INSERT INTO t VALUES(7)");
            await ExecuteAsync(session, "CREATE FUNCTION read_id() RETURNS BIGINT STABLE RETURN (SELECT app_inc(id) FROM t)");
            (await RowsAsync(session, "SELECT read_id()")).ShouldBe([[8L]]);
        }

        // Act
        var reopen = SqlDatabaseEngine.CreateBuilder("function-native");
        reopen.Options.StorageStrategy = storage.CaptureDurableImages();
        if (weakened)
        {
            reopen.Functions.Add(SqlScalarFunction.Create("app_inc", static (long n) => n + 1, SqlFunctionVolatility.Volatile));
        }
        await using var engine = await reopen.BuildAsync(CancellationToken.None);
        var db = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await db.CreateSessionAsync(CancellationToken.None);

        // Assert
        (await RowsAsync(reader, "SELECT id FROM t")).ShouldBe([[7L]]);
        (await Should.ThrowAsync<DatabaseException>(() => RowsAsync(reader, "SELECT read_id()")))
            .Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS01009");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - System relation bodies see caller metadata")]
    public async Task ExecuteAsync_SystemRelation_ShouldReadTheCallingCatalog()
    {
        await using var engine = SqlDatabaseEngine.Create("function-system", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION table_found() RETURNS TEXT STABLE RETURN " +
            "(SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'inventory')");

        (await RowsAsync(session, "SELECT table_found()")).ShouldBe([[null]]);
        await ExecuteAsync(session, "CREATE TABLE inventory(id INT)");
        (await RowsAsync(session, "SELECT table_found()")).ShouldBe([["inventory"]]);
    }
}

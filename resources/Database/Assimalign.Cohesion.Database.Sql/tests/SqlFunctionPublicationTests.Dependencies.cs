using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlFunctionPublicationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Dropping or altering an input names the dependent SQL function")]
    [InlineData("DROP TABLE readings")]
    [InlineData("ALTER TABLE readings DROP COLUMN v")]
    [InlineData("ALTER TABLE readings DROP COLUMN k")]
    [InlineData("ALTER TABLE readings RENAME COLUMN v TO newer")]
    [InlineData("ALTER TABLE readings RENAME TO newer")]
    [InlineData("ALTER TABLE readings ALTER COLUMN v TYPE BIGINT")]
    [InlineData("DROP FUNCTION scale_up(INT)")]
    public async Task ExecuteAsync_ChangeToBodyInput_ShouldNameFunction(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-input", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE readings(k INT, v INT, spare INT)");
        await ExecuteAsync(session, "INSERT INTO readings VALUES (1, 5, 10)");
        await ExecuteAsync(session, "CREATE FUNCTION scale_up(p INT) RETURNS INT IMMUTABLE RETURN p * 2");
        await ExecuteAsync(session, "CREATE FUNCTION fetch_scaled(p INT) RETURNS INT STABLE " +
            "RETURN (SELECT scale_up(v) FROM readings WHERE k = p)");
        await ExecuteAsync(session, "ALTER TABLE readings ALTER COLUMN spare TYPE BIGINT");
        await ExecuteAsync(session, "ALTER TABLE readings DROP COLUMN spare");
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await RefuseAsync(session, sql, "CS03302", "fetch_scaled");

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation);
        (await RowsAsync(session, "SELECT fetch_scaled(1)")).ShouldBe([[10]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A cascading view drop cannot orphan a function")]
    [InlineData("DROP VIEW outer_v")]
    [InlineData("DROP VIEW outer_v CASCADE")]
    [InlineData("DROP VIEW s.inner_v CASCADE")]
    [InlineData("DROP SCHEMA s CASCADE")]
    public async Task ExecuteAsync_DropViewClosure_ShouldKeepFunctionReachable(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-views", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE SCHEMA s");
        await ExecuteAsync(session, "CREATE TABLE s.readings(v INT)");
        await ExecuteAsync(session, "INSERT INTO s.readings VALUES(7)");
        await ExecuteAsync(session, "CREATE VIEW s.inner_v AS SELECT v FROM s.readings");
        await ExecuteAsync(session, "CREATE VIEW outer_v AS SELECT v FROM s.inner_v");
        await ExecuteAsync(session, "CREATE FUNCTION fetch_view() RETURNS INT STABLE RETURN (SELECT v FROM outer_v)");

        // Act
        await RefuseAsync(session, sql, "CS03302", "fetch_view");

        // Assert
        (await RowsAsync(session, "SELECT fetch_view()")).ShouldBe([[7]]);
        await ExecuteAsync(session, "DROP FUNCTION fetch_view()");
        await ExecuteAsync(session, sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DROP FUNCTION identifies the persisted caller")]
    [InlineData("CREATE VIEW dep_view AS SELECT advance(id) AS n FROM t", "dep_view")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT dep_check CHECK(advance(id) > 0)", "dep_check")]
    [InlineData("ALTER TABLE t ALTER COLUMN id SET DEFAULT advance(2)", "id")]
    [InlineData("CREATE UNIQUE INDEX dep_index ON t(id) WHERE advance(id) > 0", "dep_index")]
    [InlineData("CREATE FUNCTION dep_call(p INT) RETURNS INT IMMUTABLE RETURN advance(p)", "dep_call")]
    [InlineData("CREATE DOMAIN dep_domain AS INT CHECK(advance(VALUE) > 0)", "dep_domain")]
    public async Task ExecuteAsync_DropFunctionWithCaller_ShouldNameDependent(string declaration, string name)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-callers", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)");
        await ExecuteAsync(session, "CREATE FUNCTION advance(p INT) RETURNS INT IMMUTABLE RETURN p + 1");
        await ExecuteAsync(session, declaration);

        // Act
        await RefuseAsync(session, "DROP FUNCTION advance(INT)", "CS03302", name);

        // Assert
        (await RowsAsync(session, "SELECT advance(1)")).ShouldBe([[2]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Table-reading functions are excluded from stored row expressions")]
    [InlineData("CREATE TABLE bad(id INT CHECK(fetch_value(id) > 0))", "CS03059")]
    [InlineData("CREATE TABLE bad(id INT CHECK(wrapped(id) > 0))", "CS03059")]
    [InlineData("CREATE TABLE bad(id INT DEFAULT fetch_value(1))", "CS01076")]
    [InlineData("CREATE TABLE bad(id INT DEFAULT wrapped(1))", "CS01076")]
    [InlineData("ALTER TABLE t ALTER COLUMN id SET DEFAULT wrapped(1)", "CS01076")]
    [InlineData("ALTER TABLE t ADD COLUMN extra INT DEFAULT fetch_value(1)", "CS01076")]
    [InlineData("CREATE INDEX ix ON t(id) WHERE fetch_value(id) > 0", "CS05091")]
    [InlineData("CREATE INDEX ix ON t(id) WHERE wrapped(id) > 0", "CS05091")]
    public async Task ExecuteAsync_PersistedRowExpression_ShouldRejectIndirectReads(string declaration, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-rows", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)");
        await ExecuteAsync(session, "CREATE FUNCTION fetch_value(p INT) RETURNS INT STABLE RETURN (SELECT id FROM t WHERE id = p)");
        await ExecuteAsync(session, "CREATE FUNCTION wrapped(p INT) RETURNS INT STABLE RETURN fetch_value(p)");
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await RefuseAsync(session, declaration, code);

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replacement checks persisted callers before publishing a weaker definition")]
    [InlineData("CREATE TABLE bad(id INT CHECK(advance(id) > 0))", "CS03059")]
    [InlineData("CREATE TABLE bad(id INT DEFAULT advance(1))", "CS01076")]
    [InlineData("CREATE TABLE bad(id INT DEFAULT wrapped(1))", "CS01076")]
    [InlineData("CREATE INDEX ix ON t(id) WHERE advance(id) > 0", "CS05091")]
    public async Task ExecuteAsync_ReplacementBreaksCaller_ShouldRejectBeforePublication(string declaration, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-validate", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)");
        await ExecuteAsync(session, "CREATE FUNCTION advance(p INT) RETURNS INT IMMUTABLE RETURN p + 1");
        await ExecuteAsync(session, "CREATE FUNCTION wrapped(p INT) RETURNS INT STABLE RETURN advance(p)");
        await ExecuteAsync(session, declaration);
        ulong generation = database.Catalog.DdlGeneration;
        int changes = 0;
        database.Catalog.FunctionInvalidated += _ => changes++;

        // Act
        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT STABLE RETURN (SELECT id FROM t WHERE id = p)", code);

        // Assert
        changes.ShouldBe(0);
        database.Catalog.DdlGeneration.ShouldBe(generation);
        (await RowsAsync(session, "SELECT advance(1), wrapped(1)")).ShouldBe([[2, 2]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rejected replacement keeps nested functions, views, defaults and checks usable after recovery")]
    public async Task OpenDatabaseAsync_WeakenedCallee_ShouldPreserveEntireClosure()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("function-closure", new() { StorageStrategy = storage });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedDependentsAsync(session);
        await ExecuteAsync(session, "CREATE TABLE source_rows(k INT)");
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await RefuseAsync(session, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT STABLE RETURN (SELECT k FROM source_rows WHERE k = p)", "CS03301");
        var image = storage.CaptureDurableImages();

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation);
        await VerifyOriginalAsync(session);
        await using var after = SqlDatabaseEngine.Create("function-closure", new() { StorageStrategy = image });
        var reopened = await after.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await reopened.CreateSessionAsync(CancellationToken.None);
        reopened.Catalog.DdlGeneration.ShouldBe(generation);
        await VerifyOriginalAsync(reader);
        await ExecuteAsync(reader, "DROP TABLE source_rows");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The replacement reaches warmed view, default and check bindings through a wrapper")]
    public async Task ExecuteAsync_CompatibleReplacement_ShouldRebindClosure()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-refresh", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedDependentsAsync(session);
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await ExecuteAsync(session, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT IMMUTABLE RETURN p + 3");

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation + 1);
        await ExecuteAsync(session, "INSERT INTO guarded(id) VALUES(-2)");
        await RefuseAsync(session, "INSERT INTO guarded(id) VALUES(-3)", "CS03038");
        (await RowsAsync(session, "SELECT * FROM shown ORDER BY id")).ShouldBe([[-2, 4, 7], [1, 2, 5]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replacement cannot introduce a cycle through another function or view")]
    [InlineData("CREATE OR REPLACE FUNCTION seed() RETURNS INT STABLE RETURN seed()", "CS03301")]
    [InlineData("CREATE OR REPLACE FUNCTION seed() RETURNS INT STABLE RETURN nested_read()", "CS03301")]
    [InlineData("CREATE OR REPLACE FUNCTION seed() RETURNS INT STABLE RETURN (SELECT n FROM current_value)", "CS03301")]
    [InlineData("CREATE OR REPLACE VIEW current_value AS SELECT view_read() AS n", "CS03033")]
    public async Task ExecuteAsync_CyclicReplacement_ShouldLeaveAcyclicDefinition(string sql, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-cycle", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION seed() RETURNS INT STABLE RETURN 7");
        await ExecuteAsync(session, "CREATE FUNCTION nested_read() RETURNS INT STABLE RETURN seed()");
        await ExecuteAsync(session, "CREATE VIEW current_value AS SELECT nested_read() AS n");
        await ExecuteAsync(session, "CREATE FUNCTION view_read() RETURNS INT STABLE RETURN (SELECT n FROM current_value)");

        // Act
        await RefuseAsync(session, sql, code);

        // Assert
        (await RowsAsync(session, "SELECT view_read()")).ShouldBe([[7]]);
    }
}

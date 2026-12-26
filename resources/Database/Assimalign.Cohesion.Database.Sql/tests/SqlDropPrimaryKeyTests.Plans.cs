using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlDropPrimaryKeyTests
{
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: ON CONFLICT without a target stops arbitrating on the old key")]
    public async Task OnConflict_AfterDrop_ShouldReplan()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-conflict", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT)", token);
        await ExecAsync(session, "INSERT INTO t VALUES (1, 10)", token);
        const string upsert = "INSERT INTO t VALUES (1, 11) ON CONFLICT DO NOTHING";
        const string targeted = "INSERT INTO t VALUES (1, 12) ON CONFLICT (id) DO NOTHING";
        (await session.ExecuteAsync(upsert, cancellationToken: token)).AffectedCount.ShouldBe(0);
        (await session.ExecuteAsync(targeted, cancellationToken: token)).AffectedCount.ShouldBe(0);
        string? unmatched = await CodeAsync(session, "INSERT INTO t VALUES (1, 13) ON CONFLICT (a) DO NOTHING", token);

        // Act
        await ExecAsync(session, $"ALTER TABLE t DROP CONSTRAINT {columnKey}", token);

        // Assert
        (await session.ExecuteAsync(upsert, cancellationToken: token)).AffectedCount.ShouldBe(1);
        unmatched.ShouldNotBeNull();
        (await CodeAsync(session, targeted, token)).ShouldBe(unmatched);
        (await TextAsync(session, "SELECT id, a FROM t ORDER BY a", token)).ShouldBe(["1,10", "1,11"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: GROUP BY, DISTINCT and a cached seek replan without the key")]
    public async Task Queries_AfterDrop_ShouldReplan()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-plans", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT)", token);
        await ExecAsync(session, "INSERT INTO t VALUES (1, 10), (2, 20), (3, 30)", token);
        const string seek = "SELECT a FROM t WHERE id = 2";
        const string grouped = "SELECT id, count(*), sum(a) FROM t GROUP BY id ORDER BY id";
        const string distinct = "SELECT DISTINCT id FROM t ORDER BY id";
        (await TextAsync(session, seek, token)).ShouldBe(["20"]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe($"seek:{columnKey}");
        (await TextAsync(session, grouped, token)).ShouldBe(["1,1,10", "2,1,20", "3,1,30"]);
        (await TextAsync(session, distinct, token)).ShouldBe(["1", "2", "3"]);

        // Act
        await ExecAsync(session, $"ALTER TABLE t DROP CONSTRAINT {columnKey}", token);
        await ExecAsync(session, "INSERT INTO t VALUES (2, 21)", token);

        // Assert
        (await TextAsync(session, seek, token)).Order().ShouldBe(["20", "21"]);
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe("scan");
        (await TextAsync(session, grouped, token)).ShouldBe(["1,1,10", "2,2,41", "3,1,30"]);
        (await TextAsync(session, distinct, token)).ShouldBe(["1", "2", "3"]);
        (await TextAsync(session, "SELECT count(*) FROM t AS x JOIN t AS y ON x.id = y.id", token)).ShouldBe(["6"]);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: CASCADE and RESTRICT after the name are not part of the grammar")]
    [InlineData("CASCADE")]
    [InlineData("RESTRICT")]
    public async Task DropConstraint_Behavior_ShouldBeRefusedByParser(string behavior)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-behavior", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT)", token);

        // Act
        var failure = await FailureAsync(session, $"ALTER TABLE t DROP CONSTRAINT {columnKey} {behavior}", token);

        // Assert
        failure.Code.ShouldBe("CS00003");
        Keys(database).ShouldBe([$"{columnKey}:id"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: INFORMATION_SCHEMA and the catalog views show no key")]
    public async Task SystemViews_AfterDrop_ShouldShowNoKey()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-views", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT, b INT, a INT, CONSTRAINT pk PRIMARY KEY (id, b), CONSTRAINT uq UNIQUE (a))", token);
        const string constraints = "SELECT constraint_name, constraint_type FROM information_schema.table_constraints WHERE table_name = 't' ORDER BY constraint_name";
        const string usage = "SELECT constraint_name, column_name FROM information_schema.key_column_usage WHERE table_name = 't' ORDER BY constraint_name, ordinal_position";
        const string indexes = "SELECT index_name, column_name, is_primary_key FROM cohesion_schema.indexes WHERE table_name = 't' ORDER BY index_name, ordinal_position";
        const string columns = "SELECT column_name, is_nullable FROM information_schema.columns WHERE table_name = 't' ORDER BY ordinal_position";
        (await TextAsync(session, constraints, token)).ShouldBe(["pk,PRIMARY KEY", "uq,UNIQUE"]);
        (await TextAsync(session, usage, token)).ShouldBe(["pk,id", "pk,b", "uq,a"]);
        (await TextAsync(session, indexes, token)).ShouldBe(["pk,id,YES", "pk,b,YES", "uq,a,NO"]);

        // Act
        await ExecAsync(session, "ALTER TABLE t DROP CONSTRAINT pk", token);

        // Assert
        (await TextAsync(session, constraints, token)).ShouldBe(["uq,UNIQUE"]);
        (await TextAsync(session, usage, token)).ShouldBe(["uq,a"]);
        (await TextAsync(session, indexes, token)).ShouldBe(["uq,a,NO"]);
        (await TextAsync(session, columns, token)).ShouldBe(["id,NO", "b,NO", "a,YES"]);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Drop primary key: the table keeps its CHECK and DEFAULT bindings")]
    public async Task DropConstraint_Key_ShouldRetainBindings()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("drop-key-bindings", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, a INT DEFAULT (90 + 9), CONSTRAINT ck CHECK (a > 0))", token);
        await ExecAsync(session, "INSERT INTO t VALUES (1, 10)", token);
        database.Catalog.TryGetTable("dbo", "t", out var previous).ShouldBeTrue();
        database.Definitions.IsBound(previous).ShouldBeTrue();
        long binds = database.Definitions.BindCount;

        // Act
        await ExecAsync(session, $"ALTER TABLE t DROP CONSTRAINT {columnKey}", token);

        // Assert
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        table.ShouldNotBeSameAs(previous);
        database.Definitions.IsBound(table).ShouldBeTrue();
        await ExecAsync(session, "INSERT INTO t (id) VALUES (1)", token);
        (await CodeAsync(session, "INSERT INTO t VALUES (2, -1)", token)).ShouldBe("CS03038");
        (await TextAsync(session, "SELECT a FROM t ORDER BY a", token)).ShouldBe(["10", "99"]);
        database.Definitions.BindCount.ShouldBe(binds);
    }
}

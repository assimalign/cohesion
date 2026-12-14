using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlVirtualGenerationTests
{
    private const string Upsert = "INSERT INTO t(id,n) VALUES (1,3) ON CONFLICT(id) DO UPDATE SET n=EXCLUDED.g";

    [Theory(DisplayName = "Cohesion Test [Sql] - A virtual CHECK observes the final proposal on every write path")]
    [InlineData("INSERT INTO t(id,n) VALUES (2,1),(3,5)")]
    [InlineData("INSERT INTO t(id,n) SELECT 2,5")]
    [InlineData("UPDATE t SET n=5")]
    [InlineData("UPDATE t SET n=src.x FROM (SELECT 5 AS x) src WHERE t.id=1")]
    [InlineData(Upsert)]
    [InlineData("MERGE INTO t USING (SELECT 1 AS id) s ON t.id=s.id WHEN MATCHED THEN UPDATE SET n=5")]
    [InlineData("MERGE INTO t USING (SELECT 2 AS id) s ON t.id=s.id WHEN NOT MATCHED THEN INSERT (id,n) VALUES(s.id,5)")]
    public async Task Write_VirtualCheck_ShouldPreventViolation(string sql)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, n INT, g INT GENERATED ALWAYS AS (n*2) VIRTUAL, CHECK(g<10))");
        await ExecuteAsync(session, "INSERT INTO t(id,n) VALUES(1,2)");

        await RefuseAsync(session, sql, "CS03038");

        (await RowsAsync(session, "SELECT * FROM t")).ShouldHaveSingleItem().ShouldBe(new object?[] { 1, 2, 4 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Referential updates cannot invalidate a virtual CHECK")]
    [InlineData("UPDATE CASCADE", "UPDATE p SET id=3 WHERE id=1")]
    [InlineData("UPDATE SET NULL", "UPDATE p SET id=3 WHERE id=1")]
    [InlineData("UPDATE SET DEFAULT", "UPDATE p SET id=3 WHERE id=1")]
    [InlineData("DELETE SET NULL", "DELETE FROM p WHERE id=1")]
    [InlineData("DELETE SET DEFAULT", "DELETE FROM p WHERE id=1")]
    public async Task Cascade_VirtualCheck_ShouldRollBackBothTables(string action, string sql)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE p(id INT PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE c(fk INT DEFAULT 2 REFERENCES p(id) ON " + action +
            ", g INT GENERATED ALWAYS AS (COALESCE(fk,0)*10) VIRTUAL, CHECK(g=10))");
        await ExecuteAsync(session, "INSERT INTO p VALUES(1),(2)");
        await ExecuteAsync(session, "INSERT INTO c VALUES(1)");

        await RefuseAsync(session, sql, "CS03038");

        (await RowsAsync(session, "SELECT * FROM c")).ShouldHaveSingleItem().ShouldBe(new object?[] { 1, 10 });
        (await RowsAsync(session, "SELECT id FROM p WHERE id=1")).ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - ADD and SET validate existing rows and NOT NULL reads the virtual assignment on writes")]
    public async Task AlterTable_VirtualConstraints_ShouldValidateExistingAndNewRows()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(n INT, g INT GENERATED ALWAYS AS (n+1))");
        await ExecuteAsync(session, "INSERT INTO t VALUES(4),(NULL)");

        await RefuseAsync(session, "ALTER TABLE t ADD CONSTRAINT ck CHECK(g<4)", "CS03038");
        await RefuseAsync(session, "ALTER TABLE t ADD h INT GENERATED ALWAYS AS (n*2) VIRTUAL CHECK(h<8)", "CS03038");
        await RefuseAsync(session, "ALTER TABLE t ADD h INT GENERATED ALWAYS AS (n) NOT NULL", "CS03024");
        await RefuseAsync(session, "ALTER TABLE t ALTER g SET NOT NULL", "CS03024");
        await ExecuteAsync(session, "UPDATE t SET n=2");
        await ExecuteAsync(session, "ALTER TABLE t ADD CONSTRAINT ck CHECK(g<4)");
        await ExecuteAsync(session, "ALTER TABLE t ALTER g SET NOT NULL");
        await ExecuteAsync(session, "ALTER TABLE t ADD h INT GENERATED ALWAYS AS (12/n) VIRTUAL NOT NULL");
        await RefuseAsync(session, "INSERT INTO t VALUES (NULL)", "CS03024");
        await RefuseAsync(session, "UPDATE t SET n=NULL", "CS03024");
        await RefuseAsync(session, "INSERT INTO t VALUES (0)", "CS02001");
        await RefuseAsync(session, "INSERT INTO t VALUES (3)", "CS03038");

        var rows = await RowsAsync(session, "SELECT * FROM t");
        rows.Count.ShouldBe(2);
        foreach (var row in rows) { row.ShouldBe(new object?[] { 2, 3, 6 }); }
    }
}

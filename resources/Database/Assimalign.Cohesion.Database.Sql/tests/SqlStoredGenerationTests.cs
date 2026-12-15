using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlStoredGenerationTests
{
    private const string Create = "CREATE TABLE t (id INT PRIMARY KEY, a INT DEFAULT 4, b INT DEFAULT 3, " +
        "g INT GENERATED ALWAYS AS (10*a+b) STORED NOT NULL)";
    private const string Merge = "MERGE INTO t USING (SELECT 1 AS id, 7 AS n) s ON t.id=s.id ";

    [Theory(DisplayName = "Cohesion Test [Sql] - Every write uses the final proposed row for stored generation")]
    [InlineData("INSERT INTO t VALUES (1)", 43)]
    [InlineData("INSERT INTO t VALUES (1,2,DEFAULT,DEFAULT)", 23)]
    [InlineData("INSERT INTO t SELECT 1,6,7", 67)]
    [InlineData("INSERT INTO t (id,b) SELECT 1,2", 42)]
    [InlineData("UPDATE t SET a=b,b=a", 34, true)]
    [InlineData("UPDATE t SET g=DEFAULT,a=9", 93, true)]
    [InlineData("UPDATE t SET a=s.x,b=a FROM (SELECT 8 AS x) s WHERE t.id=1", 84, true)]
    [InlineData("INSERT INTO t VALUES (1,2,7) ON CONFLICT (id) DO UPDATE SET a=EXCLUDED.g,b=t.a", 274, true)]
    [InlineData(Merge + "WHEN MATCHED THEN UPDATE SET a=s.n,b=t.a", 74, true)]
    [InlineData(Merge + "WHEN NOT MATCHED THEN INSERT VALUES (s.id,s.n,1)", 71)]
    public async Task Execute_WritePath_ShouldGenerate(string sql, int expected, bool seed = false)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, Create);
        if (seed) { await ExecuteAsync(session, "INSERT INTO t(id) VALUES (1)"); }

        var result = await RowsAsync(session, sql + " RETURNING g");

        result.ShouldHaveSingleItem()[0].ShouldBe(expected);
        (await RowsAsync(session, "SELECT g FROM t")).ShouldHaveSingleItem()[0].ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Stored generation rejects writes during planning even for empty input")]
    [InlineData("INSERT INTO t VALUES (1,2,3,4)")]
    [InlineData("INSERT INTO t(id,g) VALUES (2,NULL)")]
    [InlineData("INSERT INTO t(id,g) OVERRIDING SYSTEM VALUE VALUES (2,1)")]
    [InlineData("INSERT INTO t(id,g) OVERRIDING USER VALUE VALUES (2,1)")]
    [InlineData("INSERT INTO t(id,g) SELECT 2,4 WHERE FALSE")]
    [InlineData("INSERT INTO t SELECT 2,2,3,4")]
    [InlineData("UPDATE t SET g=1 WHERE FALSE")]
    [InlineData("UPDATE t SET g=s.x FROM (SELECT 3 AS x) s")]
    [InlineData("INSERT INTO t(id) VALUES (1) ON CONFLICT (id) DO UPDATE SET g=excluded.g")]
    [InlineData("INSERT INTO t(id,g) VALUES (1,9) ON CONFLICT DO NOTHING")]
    [InlineData(Merge + "WHEN MATCHED THEN UPDATE SET g=s.n")]
    [InlineData(Merge + "WHEN NOT MATCHED THEN INSERT (id,g) VALUES (s.id,s.n)")]
    public async Task Execute_ExplicitAssignment_ShouldRefuse(string sql)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, Create);

        await RefuseAsync(session, sql, "CS03088");

        (await RowsAsync(session, "SELECT * FROM t")).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Generation admission checks all branches on empty tables")]
    [InlineData("g", "CS03087")]
    [InlineData("other", "CS03087")]
    [InlineData("x.n", "CS03087")]
    [InlineData("ctid", "CS01015")]
    [InlineData("tableoid", "CS01015")]
    [InlineData("@p", "CS03087")]
    [InlineData("(SELECT 1)", "CS03087")]
    [InlineData("SUM(n)", "CS03087")]
    [InlineData("ROW_NUMBER() OVER ()", "CS05076")]
    [InlineData("generate_series(1,2)", "CS01016")]
    [InlineData("readings(n)", "CS01094")]
    [InlineData("NEXT VALUE FOR seq", "CS03074")]
    [InlineData("nextval('seq')", "CS03074")]
    [InlineData("random()", "CS01016")]
    [InlineData("v(n)", "CS03087")]
    [InlineData("current_timestamp", "CS03087")]
    [InlineData("CASE WHEN TRUE THEN 1 ELSE f(n) END", "CS03087")]
    [InlineData("n > 0", "CS02064")]
    public async Task Create_InvalidGeneration_ShouldRefuse(string expression, string code)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE FUNCTION f(n INT) RETURNS INT STABLE RETURN n");
        await ExecuteAsync(session, "CREATE FUNCTION v(n INT) RETURNS INT VOLATILE RETURN n");
        await ExecuteAsync(session, "CREATE FUNCTION readings(p INT) RETURNS SETOF INT LANGUAGE SQL IMMUTABLE BEGIN ATOMIC SELECT p; END");

        await RefuseAsync(session, $"CREATE TABLE t (g INT GENERATED ALWAYS AS ({expression}) STORED, " +
            "n INT, other INT GENERATED ALWAYS AS (n) STORED)", code);

        database.Catalog.Tables.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Identity and defaults precede generation, then CHECK, index and referencing key checks see the result")]
    public async Task Execute_ForwardReferences_ShouldMaintainIndexAndKeys()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t (g INT GENERATED ALWAYS AS (a+id) STORED PRIMARY KEY, " +
            "a INT DEFAULT 5,id INT GENERATED ALWAYS AS IDENTITY, CHECK(g<10))");
        await ExecuteAsync(session, "CREATE TABLE child (fk INT REFERENCES t(g) ON UPDATE CASCADE)");
        await ExecuteAsync(session, "INSERT INTO t DEFAULT VALUES");
        await ExecuteAsync(session, "INSERT INTO child VALUES(6)");

        await ExecuteAsync(session, "UPDATE t SET a=7");

        (await RowsAsync(session, "SELECT fk FROM child")).Single()[0].ShouldBe(8);
        (await RowsAsync(session, "SELECT id FROM t WHERE g=8")).Single()[0].ShouldBe(1);
        (await RowsAsync(session, "SELECT id FROM t WHERE g=6")).ShouldBeEmpty();
        await RefuseAsync(session, "INSERT INTO t(a) VALUES (6)", "CS03037");
        await RefuseAsync(session, "UPDATE t SET a=10", "CS03038");
        await RefuseAsync(session, "UPDATE t SET a=NULL", "CS03024");
        (await RowsAsync(session, "EXPLAIN UPDATE t SET a=4")).ShouldContain(row => Equals(row[2], "Update"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Referential changes recompute stored columns before downstream key propagation")]
    [InlineData("UPDATE CASCADE", "UPDATE p SET id=3 WHERE id=1", 30)]
    [InlineData("UPDATE SET NULL", "UPDATE p SET id=3 WHERE id=1", 0)]
    [InlineData("UPDATE SET DEFAULT", "UPDATE p SET id=3 WHERE id=1", 20)]
    [InlineData("DELETE SET NULL", "DELETE FROM p WHERE id=1", 0)]
    [InlineData("DELETE SET DEFAULT", "DELETE FROM p WHERE id=1", 20)]
    public async Task Execute_Cascade_ShouldRegenerate(string action, string sql, int expected)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE c (fk INT DEFAULT 2 REFERENCES p(id) ON " + action +
            ", g INT GENERATED ALWAYS AS (COALESCE(fk,0)*10) STORED UNIQUE)");
        await ExecuteAsync(session, "CREATE TABLE d (fk INT REFERENCES c(g) ON UPDATE CASCADE)");
        await ExecuteAsync(session, "INSERT INTO p VALUES(1),(2)");
        await ExecuteAsync(session, "INSERT INTO c VALUES(1)");
        await ExecuteAsync(session, "INSERT INTO d VALUES(10)");

        await ExecuteAsync(session, sql);

        (await RowsAsync(session, "SELECT g FROM c")).Single()[0].ShouldBe(expected);
        (await RowsAsync(session, "SELECT fk FROM d")).Single()[0].ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A generated foreign key cannot be an action assignment target")]
    [InlineData("DELETE SET NULL")]
    [InlineData("DELETE SET DEFAULT")]
    [InlineData("UPDATE CASCADE")]
    [InlineData("UPDATE SET NULL")]
    [InlineData("UPDATE SET DEFAULT")]
    public async Task Create_InvalidKeyAction_ShouldRefuse(string action)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE p (id INT PRIMARY KEY)");

        await RefuseAsync(session, "CREATE TABLE t (a INT,g INT GENERATED ALWAYS AS (a+1) STORED REFERENCES p(id) ON " + action + ")", "CS03054");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failing generation expression aborts the entire multirow statement")]
    [InlineData("10/n", "2,0", "CS02001")]
    [InlineData("n*100000", "1,50000", "CS02002")]
    [InlineData("CAST(CASE WHEN n=0 THEN 'bad' ELSE '1' END AS INT)", "2,0", "CS02022")]
    public async Task Insert_FailedExpression_ShouldUndoStatement(string expression, string inputs, string code)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, $"CREATE TABLE t(n INT,g INT GENERATED ALWAYS AS ({expression}) STORED)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1)");
        string insert = "INSERT INTO t VALUES (" + inputs.Replace(",", "),(") + ")";

        await RefuseAsync(session, insert, code);
        (await RowsAsync(session, "SELECT n FROM t")).ShouldHaveSingleItem()[0].ShouldBe(1);
        await ExecuteAsync(session, "BEGIN");
        await ExecuteAsync(session, "INSERT INTO t VALUES (3)");
        await ExecuteAsync(session, "SAVEPOINT before_error");
        await RefuseAsync(session, insert, code);
        await ExecuteAsync(session, "ROLLBACK TO SAVEPOINT before_error");
        await ExecuteAsync(session, "COMMIT");

        (await RowsAsync(session, "SELECT n FROM t ORDER BY n")).Select(row => row.Single()).ShouldBe(new object?[] { 1, 3 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Generation precedes nullability and failed updates keep old rows and index keys")]
    public async Task Update_ExpressionError_ShouldPreserveRowsAndKeys()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(n INT NOT NULL, g INT GENERATED ALWAYS AS (12/COALESCE(n,0)) STORED UNIQUE)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1),(2)");

        await RefuseAsync(session, "INSERT INTO t VALUES(NULL)", "CS02001");
        await RefuseAsync(session, "UPDATE t SET n=NULL", "CS02001");
        await RefuseAsync(session, "UPDATE t SET n=CASE WHEN n=2 THEN 0 ELSE 3 END", "CS02001");

        (await RowsAsync(session, "SELECT n FROM t WHERE g=4")).ShouldBeEmpty();
        (await RowsAsync(session, "SELECT n FROM t WHERE g=6")).Single()[0].ShouldBe(2);
        (await RowsAsync(session, "SELECT n FROM t WHERE g=12")).Single()[0].ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY table omits generated columns and COPY query exports them over both transports")]
    [InlineData(false, "STORED")]
    [InlineData(true, "STORED")]
    [InlineData(false, "VIRTUAL")]
    [InlineData(true, "VIRTUAL")]
    public async Task CopyToAsync_GeneratedColumn_ShouldExportQueryValue(bool tcp, string kind)
    {
        var cancellationToken = CancellationToken.None;
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(cancellationToken);
        await connection.ExecuteAsync(Create.Replace("STORED", kind, StringComparison.Ordinal), cancellationToken: cancellationToken);
        await connection.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: cancellationToken);
        await connection.ExecuteAsync("UPDATE t SET a=8", cancellationToken: cancellationToken);

        await connection.ExecuteAsync($"ALTER TABLE t ADD h INT GENERATED ALWAYS AS (b+1) {kind}", cancellationToken: cancellationToken);
        await connection.ExecuteAsync($"CREATE TABLE only_g (g INT GENERATED ALWAYS AS (1) {kind})", cancellationToken: cancellationToken);
        await connection.ExecuteAsync("INSERT INTO only_g DEFAULT VALUES", cancellationToken: cancellationToken);

        foreach (string sql in new[] { "COPY t(g) TO STDOUT", "COPY t(a,H) TO STDOUT (FORMAT csv, HEADER)" })
        {
            using var output = new MemoryStream();
            var refused = await Should.ThrowAsync<SqlClientException>(async () => await connection.CopyToAsync(sql, output, cancellationToken));
            refused.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS01005");
            refused.ConnectionUsable.ShouldBeTrue();
            output.Length.ShouldBe(0);
        }

        foreach (var (sql, expected) in new[]
        {
            ("COPY t TO STDOUT", "1\t8\t3\n"),
            ("COPY t TO STDOUT (FORMAT csv, HEADER)", "id,a,b\n1,8,3\n"),
            ("COPY t(b,id) TO STDOUT", "3\t1\n"),
            ("COPY only_g TO STDOUT", "\n"),
            ("COPY (SELECT g,a FROM t) TO STDOUT", "83\t8\n"),
            ("COPY (SELECT g,h FROM t) TO STDOUT (FORMAT csv, HEADER)", "g,h\n83,4\n"),
        })
        {
            using var output = new MemoryStream();
            (await connection.CopyToAsync(sql, output, cancellationToken)).ShouldBe(1);
            Encoding.UTF8.GetString(output.ToArray()).ShouldBe(expected);
        }
        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.ExecuteAsync("UPDATE t SET g=5", cancellationToken: cancellationToken));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03088");
        (await connection.ExecuteScalarAsync<int>(new SqlCommand("SELECT g FROM t"), cancellationToken: cancellationToken)).ShouldBe(83);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - COPY FROM remains unsupported for generated tables")]
    public async Task Execute_CopyFrom_ShouldKeepRefusal()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, Create);

        await RefuseAsync(session, "COPY t FROM STDIN", "CK00001");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A format 42 table and index are refused without writing to the database")]
    public async Task Open_PreviousFormat_ShouldRefuseWithoutMutation()
    {
        string root = Path.Combine(Path.GetTempPath(), "stored-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(Path.Combine(TestDirectory(), "TestObjects", "StoredFormat42.zip"), root);
            var snapshot = FormatProbeCrash.Snapshot(root);
            await using var engine = SqlDatabaseEngine.Create("refuse", new() { RootPath = root });

            var failure = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("legacy"));

            failure.Diagnostics.ShouldContain(item => item.Code == "CS06041");
            failure.Message.ShouldContain("uses data-storage format 42, but this engine supports only format 45");
            FormatProbeCrash.AssertUnchanged(root, snapshot);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    private static string TestDirectory([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code)
    {
        var error = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        error.Diagnostics.First().Code.ShouldBe(code, sql + " " + error.Message);
    }
}

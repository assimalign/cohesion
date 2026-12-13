using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonbExecutionTests
{
    private const string raw = """ {"long": [1e2,-0.0],"a":0,"a":1.50} """;
    private const string canonical = """{"a": 1.50, "long": [100, 0.0]}""";

    [Theory(DisplayName = "Cohesion Test [Sql] - JSONB producers deliver canonical UTF-8")]
    [InlineData("literal")]
    [InlineData("postfix cast")]
    [InlineData("text cast")]
    [InlineData("JSON cast")]
    [InlineData("parameter")]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("merge insert")]
    [InlineData("merge update")]
    [InlineData("default")]
    [InlineData("insert select")]
    [InlineData("CTAS")]
    [InlineData("alter type")]
    [InlineData("native function")]
    [InlineData("SQL function")]
    [InlineData("JSON_QUERY")]
    public async Task ExecuteAsync_EntryPoint_ShouldProduceCanonicalValue(string entry)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("jsonb-entry");
        builder.Functions.Add(new RawJsonFunction());
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var parameters = new Dictionary<string, object?> { ["doc"] = raw };
        string query = "SELECT j FROM t";
        switch (entry)
        {
            case "literal": query = $"SELECT JSONB '{raw}'"; break;
            case "postfix cast": query = $"SELECT '{raw}'::JSONB"; break;
            case "text cast": query = $"SELECT CAST('{raw}'::TEXT AS JSONB)"; break;
            case "JSON cast": query = $"SELECT CAST('{raw}'::JSON AS JSONB)"; break;
            case "parameter": query = "SELECT CAST(@doc AS JSONB)"; break;
            case "native function": query = "SELECT make_document()"; break;
            case "JSON_QUERY": query = "SELECT JSON_QUERY(@doc,'$' RETURNING JSONB)"; break;
            case "SQL function":
                await session.ExecuteAsync("CREATE FUNCTION make_sql_document(p TEXT) RETURNS JSONB RETURN CAST(p AS JSONB)");
                query = "SELECT make_sql_document(@doc)";
                break;
            case "CTAS":
                await session.ExecuteAsync("CREATE TABLE t AS SELECT @doc::JSONB AS j", parameters);
                break;
            case "alter type":
                await session.ExecuteAsync("CREATE TABLE t(j TEXT)");
                await session.ExecuteAsync("INSERT INTO t VALUES(@doc)", parameters);
                await session.ExecuteAsync("ALTER TABLE t ALTER COLUMN j TYPE JSONB USING CAST(j AS JSONB)");
                break;
            case "default":
                await session.ExecuteAsync($"CREATE TABLE t(id INT,j JSONB DEFAULT '{raw}'::JSONB)");
                await session.ExecuteAsync("INSERT INTO t(id) VALUES(1)");
                break;
            default:
                await session.ExecuteAsync("CREATE TABLE t(id INT,j JSONB)");
                if (entry is "update" or "merge update") { await session.ExecuteAsync("INSERT INTO t VALUES(1,NULL)"); }
                string statement = entry switch
                {
                    "insert" => "INSERT INTO t VALUES(1,@doc)",
                    "insert select" => "INSERT INTO t SELECT 1,CAST(@doc AS JSONB)",
                    "update" => "UPDATE t SET j=@doc WHERE id=1",
                    "merge insert" => "MERGE INTO t USING (SELECT 1 AS id) s ON t.id=s.id WHEN NOT MATCHED THEN INSERT(id,j) VALUES(s.id,@doc)",
                    "merge update" => "MERGE INTO t USING (SELECT 1 AS id) s ON t.id=s.id WHEN MATCHED THEN UPDATE SET j=@doc",
                    _ => throw new ArgumentOutOfRangeException(nameof(entry)),
                };
                await session.ExecuteAsync(statement, parameters);
                break;
        }
        var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters);
        await using (result)
        {
            result.Columns[0].Type.ShouldBe(Types.DatabaseType.JsonBinary);
            var values = new List<byte[]>();
            await foreach (var row in result.GetRowsAsync()) { values.Add(row.GetValue(0).ShouldBeOfType<byte[]>()); }
            Encoding.UTF8.GetString(values.ShouldHaveSingleItem()).ShouldBe(canonical);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB rows retain scale through reopen, extraction and COPY")]
    public async Task OpenDatabaseAsync_Jsonb_ShouldPreserveCanonicalOutput()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("jsonb-write", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE t(j JSONB PRIMARY KEY)");
            await session.ExecuteAsync($"INSERT INTO t VALUES('{raw}'::JSONB)");
        }
        await using var reopened = SqlDatabaseEngine.Create("jsonb-read", new() { StorageStrategy = storage.CaptureDurableImages() });
        var database = await reopened.OpenDatabaseAsync("db");
        await using var reader = await database.CreateSessionAsync();
        var row = (await SqlPredicateExecutionTests.RowsAsync(reader,
            "SELECT j->>'long',j->>'a',JSON_QUERY(j,'$.long' RETURNING TEXT) FROM t")).ShouldHaveSingleItem();
        row.ShouldBe(new object?[] { "[100, 0.0]", "1.50", "[100, 0.0]" });
        using var output = new MemoryStream();
        (await reader.CopyToAsync("COPY t TO STDOUT", output)).ShouldBe(1);
        Encoding.UTF8.GetString(output.ToArray()).ShouldBe(canonical + "\n");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A format 41 JSONB heap and primary index are refused before any writes")]
    public async Task OpenDatabaseAsync_PreviousJsonbFormat_ShouldRefuse()
    {
        string directory = Path.Combine(Path.GetTempPath(), "sql-jsonb-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(Path.Combine(TestDirectory(), "TestObjects", "JsonbFormat41.zip"), directory);
            var before = FormatProbeCrash.Snapshot(directory);
            await using var engine = SqlDatabaseEngine.Create("jsonb-refusal", new() { RootPath = directory });
            var error = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("legacy"));
            error.Diagnostics.ShouldContain(d => d.Code == "CS06041");
            error.Message.ShouldContain("uses data-storage format 41, but this engine supports only format 42");
            FormatProbeCrash.AssertUnchanged(directory, before);
        }
        finally { if (Directory.Exists(directory)) { Directory.Delete(directory, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB scale equivalence survives grouping, distinct, joins and set operations")]
    public async Task ExecuteAsync_ScaleVariants_ShouldShareEqualityClass()
    {
        await using var engine = SqlDatabaseEngine.Create("jsonb-sets", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT,j JSONB)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,'1.00'),(2,'1.0'),(3,'10'),(4,'2')");
        var rows = await SqlPredicateExecutionTests.RowsAsync(session, "SELECT j,COUNT(*) FROM t GROUP BY j ORDER BY j");
        rows.Select(r => Encoding.UTF8.GetString((byte[])r[0]!)).ShouldBe(new[] { "1.00", "2", "10" });
        rows.Select(r => (long)r[1]!).ShouldBe(new long[] { 2, 1, 1 });
        var distinct = await SqlPredicateExecutionTests.RowsAsync(session, "SELECT DISTINCT j FROM t ORDER BY j");
        distinct.Select(r => Encoding.UTF8.GetString((byte[])r[0]!)).ShouldBe(new[] { "1.00", "2", "10" });
        const string join = "SELECT a.id,b.id FROM t a JOIN t b ON a.j=b.j";
        (await SqlPredicateExecutionTests.RowsAsync(session, "EXPLAIN " + join)).ShouldContain(r => Equals(r[2], "HashJoin"));
        (await SqlPredicateExecutionTests.RowsAsync(session, join)).Count.ShouldBe(6);
        foreach (var (op, count) in new[] { ("UNION", 1), ("INTERSECT", 1), ("EXCEPT", 0) })
        {
            (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT j FROM t WHERE id=1 {op} SELECT j FROM t WHERE id=2")).Count.ShouldBe(count);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSONB keys arbitrate equal scales and seek numeric ranges")]
    [InlineData("PRIMARY KEY")]
    [InlineData("UNIQUE")]
    public async Task ExecuteAsync_Index_ShouldSeekAndEnforceStructuralKeys(string constraint)
    {
        await using var engine = SqlDatabaseEngine.Create("jsonb-seeks", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync($"CREATE TABLE t(j JSONB {constraint},id INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES('10',1),('2.00',2),('3',3)");
        var duplicate = await Should.ThrowAsync<SqlConstraintViolationException>(
            async () => await session.ExecuteAsync("INSERT INTO t VALUES('2.0',4)"));
        duplicate.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03037");
        foreach (var (predicate, expected) in new[] { ("j='2.0'::JSONB", new[] { 2 }), ("j>='2.0'::JSONB AND j<'10'::JSONB", new[] { 2, 3 }) })
        {
            string sql = "SELECT id FROM t WHERE " + predicate;
            (await SqlPredicateExecutionTests.RowsAsync(session, "EXPLAIN " + sql)).ShouldContain(r => Equals(r[2], "IndexSeek"));
            (await SqlPredicateExecutionTests.RowsAsync(session, sql)).Select(r => (int)r[0]!).Order().ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Native ANYELEMENT binary results honor the resolved JSONB type")]
    [InlineData("element_document(JSONB 'null')", "")]
    [InlineData("element_document(CAST(NULL AS JSONB))", "")]
    [InlineData("aggregate_document(j)", " FROM t")]
    [InlineData("aggregate_document(j)", " FROM t WHERE 1=0")]
    public async Task ExecuteAsync_JsonbElement_ShouldNormalizeNativeResult(string expression, string source)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("jsonb-anyelement");
        builder.Functions.Add(new ElementDocument());
        builder.Functions.Add(new AggregateDocument());
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(j JSONB)");
        await session.ExecuteAsync("INSERT INTO t VALUES('null')");
        var rows = await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT {expression}, {expression}=JSONB '{canonical}'{source}");
        var row = rows.ShouldHaveSingleItem();
        Encoding.UTF8.GetString((byte[])row[0]!).ShouldBe(canonical);
        row[1].ShouldBe(true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Canonical JSONB bytes retain binary assignment and explicit cast rules")]
    public async Task ExecuteAsync_JsonbAsBinary_ShouldKeepAssignmentAndCastContracts()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("jsonb-bytea");
        builder.Functions.Add(new DocumentBytes());
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(b BYTEA)");
        await session.ExecuteAsync($"INSERT INTO t SELECT JSONB '{raw}'");
        var row = (await SqlPredicateExecutionTests.RowsAsync(session,
            $"SELECT b=document_bytes(JSONB '{raw}'),b FROM t")).ShouldHaveSingleItem();
        row[0].ShouldBe(true);
        Encoding.UTF8.GetString((byte[])row[1]!).ShouldBe(canonical);
        var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
            await SqlPredicateExecutionTests.RowsAsync(session, "SELECT CAST(JSONB 'true' AS BYTEA)"));
        refusal.Diagnostics.ShouldContain(d => d.Code == "CS02011");
    }

    private sealed class DocumentBytes : SqlScalarFunction
    {
        internal DocumentBytes() : base("document_bytes", [SqlType.Jsonb], SqlType.Binary) { }
        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => arguments[0];
    }

    private sealed class ElementDocument : SqlScalarFunction
    {
        internal ElementDocument() : base("element_document", [SqlType.AnyElement], SqlType.AnyElement,
            nullBehavior: SqlNullBehavior.CalledOnNullInput) { }
        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => SqlValue.FromBinary(Encoding.UTF8.GetBytes(raw));
    }

    private sealed class AggregateDocument : SqlAggregateFunction
    {
        internal AggregateDocument() : base("aggregate_document", [SqlType.AnyElement], SqlType.AnyElement) { }
        protected override SqlAggregateAccumulator CreateAccumulatorCore(scoped in SqlFunctionContext context) => new DocumentAccumulator();

        private sealed class DocumentAccumulator : SqlAggregateAccumulator
        {
            protected override void AddCore(scoped in SqlArguments arguments) { }
            protected override SqlValue FinishCore() => SqlValue.FromBinary(Encoding.UTF8.GetBytes(raw));
        }
    }

    private static string TestDirectory([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    private sealed class RawJsonFunction : SqlScalarFunction
    {
        internal RawJsonFunction() : base("make_document", [], SqlType.Jsonb) { }
        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => SqlValue.FromBinary(Encoding.UTF8.GetBytes(raw));
    }
}

using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

// PostgreSQL 16 lacks the integer and string methods. Its JSONB vars also
// lose SQL temporal types and cannot represent SQL expression evaluation.
public sealed class SqlJsonTablePostgres17Tests
{
    // REL_17_11 jsonpath_exec.c executeItemOptUnwrapTarget 1531-1591, 1593-1640
    // converts a numeric through numeric_int4_opt_error and a Boolean through
    // its full JSON spelling. JsonTableGetValue 4442-4480 uses each row item.
    [Theory(DisplayName = "Cohesion Test [Sql] - JSON_TABLE supports PostgreSQL 17 item methods on selectors and columns")]
    [InlineData("""'["7",2.5]', '$[*].integer()' COLUMNS (n INT PATH '$')""", 7, 3)]
    [InlineData("'[true,false]', '$[*]' COLUMNS (s TEXT PATH '$.string()')", "true", "false")]
    public async Task ExecuteAsync_Methods_ShouldUseTypedPathResults(string args, object first, object second)
    {
        await using var engine = SqlDatabaseEngine.Create("jt-methods", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        var rows = await SqlJsonTableTests.RowsAsync(session, "SELECT * FROM JSON_TABLE(" + args + ") jt");

        rows.ShouldBe([[first], [second]]);
    }

    // REL_17_11 jsonpath_exec.c GetJsonPathVar 2979-3020, JsonItemFromDatum
    // 3069-3080 and executeItemOptUnwrapTarget 1090-1100 retain DATE and use
    // the first named argument. A JSON string would have type string.
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE exposes a typed PASSING variable to nested column paths")]
    public async Task ExecuteAsync_DateVariable_ShouldKeepItsSqlType()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-date", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = """
            SELECT * FROM JSON_TABLE('{}', '$' PASSING DATE '2024-02-29' AS d, 'later' AS d
                COLUMNS (NESTED '$' COLUMNS (kind TEXT PATH '$d.type()', s TEXT PATH '$d'))) jt
            """;

        (await SqlJsonTableTests.RowsAsync(session, sql)).ShouldBe([["date", "2024-02-29"]]);
    }

    // REL_17_11 parse_jsontable.c transformJsonTableColumn 435 copies
    // PASSING into each column. execExpr.c ExecInitJsonExpr 4286-4307
    // evaluates the arguments on each call by JsonTableGetValue 4442-4480.
    // The PostgreSQL 16 vars object cannot represent these calls.
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE evaluates volatile arguments for active columns only")]
    public async Task ExecuteAsync_VolatilePassing_ShouldFollowActiveColumns()
    {
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("jt-volatile");
        builder.Functions.Add(SqlScalarFunction.Create("counter_value", (int value) => ++calls + value, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = """
            SELECT jt.* FROM (VALUES (10)) v(k)
            CROSS JOIN JSON_TABLE('[1,2]', '$[*]' PASSING counter_value(v.k) AS n
                COLUMNS (i FOR ORDINALITY, x INT PATH '$n', NESTED '$.absent' COLUMNS (y INT PATH '$n'))) jt
            """;

        (await SqlJsonTableTests.RowsAsync(session, sql)).ShouldBe([[1, 12, null], [2, 13, null]]);
        calls.ShouldBe(3);
    }

    // REL_17_11 nodeTableFuncscan.c tfuncFetchRows 294-311 initializes the
    // scan before checking the document. jsonpath_exec.c JsonTableInitOpaque
    // 4113-4145 evaluates even unused PASSING operands in that initialization.
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE evaluates PASSING before a NULL document skips the scan")]
    public async Task ExecuteAsync_NullDocument_ShouldStillEvaluatePassing()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-null", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        (await SqlJsonTableTests.FailureAsync(session,
            "SELECT * FROM JSON_TABLE(NULL, '$' PASSING 1/0 AS unused COLUMNS (x INT) EMPTY ON ERROR) jt")).ShouldBe("CS02001");
    }
}

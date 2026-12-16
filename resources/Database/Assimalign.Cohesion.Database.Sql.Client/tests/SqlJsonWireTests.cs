using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlJsonWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - JSON constructors bind new parameter keys and values over each transport")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_JsonConstructorParameters_ShouldUseEachExecutionValues(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("""
            SELECT JSON_OBJECT(@key : @document::JSONB WITH UNIQUE KEYS), JSONB_BUILD_OBJECT(@key, @value),
                   JSON_ARRAYAGG(@document::JSONB RETURNING JSONB),
                   JSON_OBJECTAGG(@key : @value RETURNING TEXT)
            """);
        command.Parameters.Add("key", "first");
        command.Parameters.Add("document", """{"z": 1, "z": 2}""");
        command.Parameters.Add("value", 17);

        var first = await connection.QueryAsync(command, SqlClientTestHarness.Timeout());

        first.Columns.Select(column => column.Type).ShouldBe(new[]
        {
            Types.DatabaseType.JsonBinary, Types.DatabaseType.JsonBinary, Types.DatabaseType.JsonBinary, Types.DatabaseType.String,
        });
        var row = first.ShouldHaveSingleItem();
        Encoding.UTF8.GetString(row[0].ShouldBeOfType<byte[]>()).ShouldBe("""{"first": {"z": 2}}""");
        Encoding.UTF8.GetString(row[1].ShouldBeOfType<byte[]>()).ShouldBe("""{"first": 17}""");
        Encoding.UTF8.GetString(row[2].ShouldBeOfType<byte[]>()).ShouldBe("""[{"z": 2}]""");
        row[3].ShouldBe("""{ "first" : 17 }""");

        command.Parameters["key"] = "second";
        command.Parameters["document"] = """[3, 4]""";
        command.Parameters["value"] = 19;
        row = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        Encoding.UTF8.GetString(row[0].ShouldBeOfType<byte[]>()).ShouldBe("""{"second": [3, 4]}""");
        Encoding.UTF8.GetString(row[1].ShouldBeOfType<byte[]>()).ShouldBe("""{"second": 19}""");
        Encoding.UTF8.GetString(row[2].ShouldBeOfType<byte[]>()).ShouldBe("[[3, 4]]");
        row[3].ShouldBe("""{ "second" : 19 }""");

        command.Parameters["key"] = null;
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(command, SqlClientTestHarness.Timeout()));
        failure.Diagnostics[0].Code.ShouldBe("CS02097");
        failure.ConnectionUsable.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - JSONB operators bind both operands over InMemory and TCP")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_JsonbOperatorParameters_ShouldReturnBooleanResultsAsync(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("""
            SELECT @document::JSONB@>@needle::JSONB, @needle::JSONB<@@document::JSONB,
                   @document::JSONB?@key, @document::JSONB?|@keys::JSONB, @document::JSONB?&@keys::JSONB
            """);
        command.Parameters.Add("document", """{"a":[1,2],"b":0}""");
        command.Parameters.Add("needle", """{"a":[2.0]}""");
        command.Parameters.Add("key", "a");
        command.Parameters.Add("keys", """["a","b",null]""");

        var result = await connection.QueryAsync(command, SqlClientTestHarness.Timeout());

        result.Columns.Count.ShouldBe(5);
        result.Columns.ShouldAllBe(column => column.Type == Types.DatabaseType.Boolean);
        var first = result.ShouldHaveSingleItem();
        Enumerable.Range(0, 5).Select(index => first[index]).ShouldBe(new object?[] { true, true, true, true, true });

        command.Parameters["document"] = """{"b":0}""";
        var second = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        Enumerable.Range(0, 5).Select(index => second[index]).ShouldBe(new object?[] { false, false, false, true, false });

        command.Parameters["document"] = null;
        var third = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        Enumerable.Range(0, 5).Select(index => third[index]).ShouldAllBe(value => value == null);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - SQL types normalize text parameters over each transport")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task QueryAsync_JsonbTextParameter_ShouldReturnCanonicalUtf8(bool tcp, bool assignment)
    {
        const string raw = """ {"b": 1,"long":-0.0, "b":1.50e+0} """;
        const string expected = """{"b": 1.50, "long": 0.0}""";
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand(assignment ? "INSERT INTO t VALUES(@doc)" : "SELECT CAST(@doc AS JSONB)");
        command.Parameters.Add("doc", raw);
        if (assignment)
        {
            await connection.ExecuteAsync("CREATE TABLE t(j JSONB)", cancellationToken: SqlClientTestHarness.Timeout());
            await connection.ExecuteAsync(command, SqlClientTestHarness.Timeout());
            command = new SqlCommand("SELECT j FROM t");
        }
        var result = await connection.QueryAsync(command, SqlClientTestHarness.Timeout());
        result.Columns[0].Type.ShouldBe(Types.DatabaseType.JsonBinary);
        Encoding.UTF8.GetString(result.ShouldHaveSingleItem()[0].ShouldBeOfType<byte[]>()).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - SQL/JSON: statement budget refusal preserves InMemory/TCP connections (#1722)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_JsonPathBudget_ShouldRefuseAndRecoverAsync(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp, configureEngine: options => options.StatementMemoryBudget = 32_768);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("SELECT JSON_QUERY(@doc,'$[*]' WITH WRAPPER NULL ON ERROR)");
        command.Parameters.Add("doc", "[" + string.Join(',', Enumerable.Repeat("1", 1000)) + "]");
        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(command, SqlClientTestHarness.Timeout()));
        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        failure.ConnectionUsable.ShouldBeTrue();
        (await connection.QueryAsync("SELECT JSON_EXISTS('{}','$')", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe(true);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - SQL/JSON: typed paths and behaviors cross InMemory and TCP (#1722)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_JsonPaths_ShouldPreserveTypesAndErrorsAsync(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("SELECT JSON_VALUE(@doc,@path RETURNING INT), JSON_QUERY(@doc,'$.a[*]' WITH WRAPPER), JSON_EXISTS(@doc,'$.missing'), JSON_VALUE(@doc,'$.missing' DEFAULT 'empty' ON EMPTY), JSON_EXISTS(@doc,'strict $.missing' UNKNOWN ON ERROR), JSON_VALUE(NULL,'$'), JSON_VALUE('false','$' RETURNING BOOLEAN), JSON_QUERY('true','$' RETURNING BOOLEAN)");
        command.Parameters.Add("doc", "{\"a\":[1,null,3]}");
        command.Parameters.Add("path", "$.a[last]");
        // Act
        var row = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        // Assert
        row[0].ShouldBe(3);
        row[1].ShouldBeOfType<byte[]>().ShouldBe(Encoding.UTF8.GetBytes("[1, null, 3]"));
        row[2].ShouldBe(false); row[3].ShouldBe("empty"); row[4].ShouldBeNull(); row[5].ShouldBeNull();
        row[6].ShouldBe(false); row[7].ShouldBe(true);
        foreach (var (sql, code) in new[]
        {
            ("SELECT JSON_VALUE('broken','$' NULL ON ERROR)", "CS02078"),
            ("SELECT JSON_VALUE('{}','$.a' ERROR ON EMPTY)", "CS02083"),
            ("SELECT JSON_EXISTS('{}','strict $.a' ERROR ON ERROR)", "CS02082"),
            ("SELECT JSON_VALUE('[1,2]','$[*]' ERROR ON ERROR)", "CS05093"),
            ("SELECT JSON_VALUE('{}','$.datetime(\"YYYY\")')", "CS02081"),
            ("SELECT JSON_QUERY('{}','$'||'.a')", "CS01068"),
        })
        {
            var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(sql, cancellationToken: SqlClientTestHarness.Timeout()));
            failure.Diagnostics[0].Code.ShouldBe(code);
            failure.ConnectionUsable.ShouldBeTrue();
        }
        (await connection.QueryAsync("SELECT JSON_VALUE('42','$' RETURNING INT)", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe(42);
        (await connection.QueryAsync("SELECT JSON_VALUE('{}','$.type()')", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe("object");
        (await connection.QueryAsync("SELECT JSON_QUERY('{\"a\":[1,[2]]}','$.**{2}' RETURNING TEXT WITH WRAPPER)", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe("[1, [2]]");
        (await connection.QueryAsync("SELECT JSON_VALUE('{\"a\":[1,2,3]}','$.a[*]?(@ == $x)' PASSING 2 AS x RETURNING INT)", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - JSON: extraction, predicates, scalar casts and refusals cross InMemory and TCP (#1722)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_JsonAccess_ShouldPreserveValuesAndConnectionAsync(bool tcp)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        var command = new SqlCommand("SELECT CAST(@doc AS JSON)->'a'->>0, CAST(@doc AS JSONB)->'a'->-1, CAST(@doc AS JSON)->'n', CAST(@doc AS JSON)->>'n', CAST(@doc AS JSON)->'missing', @doc IS JSON OBJECT, 'broken' IS NOT JSON, NULL IS JSON, CAST('12.5' AS JSONB)::INT, CAST('true' AS JSON)::BOOLEAN, CAST(CAST('\"x\"' AS JSON) AS TEXT)");
        command.Parameters.Add("doc", "{\"a\":[\"café\",null,3],\"n\":null}");
        // Act
        var row = (await connection.QueryAsync(command, SqlClientTestHarness.Timeout())).ShouldHaveSingleItem();
        // Assert
        row[0].ShouldBe("café");
        row[1].ShouldBeOfType<byte[]>().ShouldBe(Encoding.UTF8.GetBytes("3"));
        row[2].ShouldBe("null"); row[3].ShouldBeNull(); row[4].ShouldBeNull();
        row[5].ShouldBe(true); row[6].ShouldBe(true); row[7].ShouldBeNull();
        row[8].ShouldBe(13); row[9].ShouldBe(true); row[10].ShouldBe("\"x\"");
        foreach (var (sql, code) in new[]
        {
            ("SELECT 1 -> 'a'", "CS01067"),
            ("SELECT CAST('{}' AS JSON)::INT", "CS02079"),
            ("SELECT CAST('broken' AS JSON)->'a'", "CS02022"),
            ("SELECT CAST('1e100' AS JSONB)::INT", "CS02002"),
        })
        {
            var error = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(sql, cancellationToken: SqlClientTestHarness.Timeout()));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
            error.ConnectionUsable.ShouldBeTrue();
        }
        await connection.ExecuteAsync("CREATE TABLE j(doc JSON)", cancellationToken: SqlClientTestHarness.Timeout());
        var invalid = await Should.ThrowAsync<SqlClientException>(async () => await connection.ExecuteAsync("INSERT INTO j VALUES('broken')", cancellationToken: SqlClientTestHarness.Timeout()));
        invalid.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02078");
        invalid.ConnectionUsable.ShouldBeTrue();
        (await connection.QueryAsync("SELECT COUNT(*) FROM j", cancellationToken: SqlClientTestHarness.Timeout())).ShouldHaveSingleItem()[0].ShouldBe(0L);
    }
}

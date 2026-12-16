using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Language.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlJsonTableParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSON_TABLE renders stable paths, types, aliases and behavior clauses")]
    [InlineData("JSON_TABLE(d, '$' COLUMNS (a INT, b JSON, c JSONB, ok BOOLEAN EXISTS))")]
    [InlineData("JSON_TABLE(d, '$[*]' AS root PASSING @a AS n, 2 AS \"N\" COLUMNS (i FOR ORDINALITY, a INT DEFAULT 2 ON EMPTY ERROR ON ERROR, b INT EXISTS UNKNOWN ON ERROR) ERROR ON ERROR) t")]
    [InlineData("LATERAL JSON_TABLE(d, '$' COLUMNS (NESTED '$.a' AS p COLUMNS (j FOR ORDINALITY, NESTED PATH '$' COLUMNS (a TEXT)), x VARCHAR(20) FORMAT JSON PATH '$.x' EMPTY ARRAY ON EMPTY EMPTY OBJECT ON ERROR, NESTED '$.b' COLUMNS (y BOOL EXISTS PATH '$'))) AS t(u,v)")]
    [InlineData("JSON_TABLE(d, '$' COLUMNS (a TEXT WITH CONDITIONAL ARRAY WRAPPER, b JSONB PATH '$' WITHOUT WRAPPER OMIT QUOTES ON SCALAR STRING, c JSON WITH UNCONDITIONAL WRAPPER KEEP QUOTES) EMPTY ARRAY ON ERROR)")]
    [InlineData("JSON_TABLE(d FORMAT JSON, '$' AS \"Case\" COLUMNS (\"a.b\" TEXT, \"with\"\"quote\" NUMERIC(6,2), nested TEXT KEEP QUOTES, c TEXT PATH '$' WITH WRAPPER))")]
    [InlineData("\"json_table\"(d) AS v")]
    [InlineData("json_table(1, columns(2)) AS v")]
    [InlineData("JSON_TABLE(d, '$' COLUMNS (a TIME WITHOUT WRAPPER, b TIMESTAMP WITH CONDITIONAL WRAPPER))")]
    public void Render_Source_ShouldRoundTrip(string source)
    {
        var original = Parse("SELECT * FROM " + source);
        string canonical = SqlExpressionRenderer.Render(original);
        var reparsed = Parse(canonical);

        SqlTreeDump.Dump(reparsed).ShouldBe(SqlTreeDump.Dump(original));
        SqlExpressionRenderer.Render(reparsed).ShouldBe(canonical);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - JSON_TABLE selectors keep explicit names and derive escaped member paths")]
    public void Parse_ImplicitPaths_ShouldUseFoldedOrQuotedNames()
    {
        var query = Parse("SELECT * FROM JSON_TABLE(d, '$' AS r COLUMNS (NESTED '$.a' AS p COLUMNS (j FOR ORDINALITY), X INT, \"A.b\" JSONB, f BOOL EXISTS)) t");
        var root = query.From.Single().Table.ShouldBeOfType<SqlTableFunctionReference>().JsonTable.ShouldNotBeNull();

        root.Name.ShouldBe("r");
        root.Query.OnError.ShouldBe(SqlJsonBehavior.EmptyArray);
        root.Nested.Single().Name.ShouldBe("p");
        root.Nested.Single().Columns.Single().Expression.ShouldBeNull();
        root.Columns.Select(c => c.Expression!.Kind).ShouldBe([SqlJsonFunctionKind.Value, SqlJsonFunctionKind.Query, SqlJsonFunctionKind.Exists]);
        root.Columns.Select(c => ((SqlLiteralExpression)c.Expression!.Path).Value).ShouldBe(["$.\"x\"", "$.\"A.b\"", "$.\"f\""]);
        root.Columns[2].Expression!.OnError.ShouldBe(SqlJsonBehavior.False);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSON_TABLE refuses invalid paths, declarations and behaviors")]
    [InlineData("@p COLUMNS (x INT)", "CS01068")]
    [InlineData("'$' COLUMNS (x INT PATH @p)", "CS01068")]
    [InlineData("'$' COLUMNS (NESTED PATH @p COLUMNS (a INT))", "CS01068")]
    [InlineData("'$' COLUMNS ()")]
    [InlineData("'$' COLUMNS (x)")]
    [InlineData("'$' COLUMNS (x INT, X TEXT)", "CS01097")]
    [InlineData("'$' AS p COLUMNS (NESTED '$' AS p COLUMNS (a INT))", "CS01097")]
    [InlineData("'$' COLUMNS (x INT, NESTED '$' COLUMNS (x INT))", "CS01097")]
    [InlineData("'$' COLUMNS (x FOR ORDINALITY, y FOR ORDINALITY)")]
    [InlineData("'$' COLUMNS (x FOR ORDINALITY PATH '$')")]
    [InlineData("'$' COLUMNS (x INT EMPTY ON EMPTY)")]
    [InlineData("'$' COLUMNS (x INT TRUE ON ERROR)")]
    [InlineData("'$' COLUMNS (x INT NULL ON ERROR NULL ON EMPTY)")]
    [InlineData("'$' COLUMNS (x INT ERROR ON ERROR NULL ON ERROR)")]
    [InlineData("'$' COLUMNS (x INT EXISTS FALSE ON EMPTY)")]
    [InlineData("'$' COLUMNS (x INT EXISTS NULL ON ERROR)")]
    [InlineData("'$' COLUMNS (x JSONB UNKNOWN ON ERROR)")]
    [InlineData("'$' COLUMNS (x JSONB WITH WRAPPER OMIT QUOTES)")]
    [InlineData("'$' COLUMNS (x TEXT FORMAT JSON EXISTS)")]
    [InlineData("'$' COLUMNS (x INT) NULL ON ERROR")]
    [InlineData("'$' COLUMNS (x INT) ERROR ON EMPTY")]
    [InlineData("'$' COLUMNS (x INT) EMPTY OBJECT ON ERROR")]
    [InlineData("'$' COLUMNS (x INT) PLAN (r OUTER p)", "CK00001")]
    [InlineData("'$' COLUMNS (x INT) PLAN DEFAULT (OUTER, UNION)", "CK00001")]
    public void Parse_InvalidSource_ShouldRefuse(string body, string code = "CS00003")
    {
        var result = new SqlQueryParser().Parse("SELECT * FROM JSON_TABLE(d, " + body + ") t;");
        result.Diagnostics.ShouldContain(d => d.Code == code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSON_TABLE belongs directly in FROM with its own column list")]
    [InlineData("JSON_TABLE(d, '$' COLUMNS (x INT))", "CS01094")]
    [InlineData("* FROM ROWS FROM (JSON_TABLE(d, '$' COLUMNS (x INT)))", "CS00003")]
    [InlineData("* FROM JSON_TABLE(d, '$' COLUMNS (x INT)) WITH ORDINALITY", "CS00003")]
    [InlineData("* FROM JSON_TABLE(d, '$' COLUMNS (x INT)) AS (a INT)", "CS01093")]
    [InlineData("* FROM JSON_TABLE(d, '$' COLUMNS (x INT)) jt(a INT)", "CS01093")]
    public void Parse_MisplacedSource_ShouldRefuse(string query, string code)
    {
        var result = new SqlQueryParser().Parse("SELECT " + query + ";");
        result.Diagnostics.ShouldContain(d => d.Code == code);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - NESTED paths observe the expression depth limit")]
    public void Parse_ExcessiveNesting_ShouldRefuseBeforeStackExhaustion()
    {
        var parser = new SqlQueryParser(new SqlQueryParserOptions { ExpressionNestingLimit = 32 });
        string nested = string.Concat(Enumerable.Repeat("NESTED '$' COLUMNS (", 1000));
        var statement = parser.Parse("SELECT * FROM JSON_TABLE(d, '$' COLUMNS (" + nested + "n INT" + new string(')', 1002) + ";");
        statement.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS00006");
    }

    private static SqlSelectExpression Parse(string sql)
    {
        var statement = (SqlQueryStatement)new SqlQueryParser().Parse(sql + ";");
        statement.Diagnostics.ShouldBeEmpty(sql);
        return statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
    }
}

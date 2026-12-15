using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlEnumTextTests
{
    private static async Task SeedAsync(SqlDatabaseSession session)
    {
        await ExecuteAsync(session, "CREATE TYPE mood AS ENUM ('sad','ok','happy')");
        await ExecuteAsync(session, "CREATE DOMAIN feeling AS mood");
        await ExecuteAsync(session, "CREATE FUNCTION echo(x mood) RETURNS mood IMMUTABLE RETURN x");
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY, v mood)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1,'sad'),(2,'happy'),(3,NULL)");
    }

    // PostgreSQL 16.15 reports 42883 for each implicit STRING_AGG argument.
    // Cast the argument to TEXT there. For DISTINCT with an enum sort
    // key, deduplicate first to keep the declaration order (see below).
    [Theory(DisplayName = "Cohesion Test [Sql] - String aggregates use the label of the complete enum expression")]
    [InlineData("string_agg(v, ',')", "sad,happy")]
    [InlineData("string_agg(v, ',' ORDER BY id)", "sad,happy")]
    [InlineData("string_agg(DISTINCT v, ',' ORDER BY v)", "sad,happy")]
    [InlineData("string_agg(v, ',' ORDER BY id) FILTER (WHERE id > 1)", "happy")]
    [InlineData("string_agg('a', v)", "ahappyaa")]
    [InlineData("string_agg('a', v ORDER BY id DESC)", "ahappyasada")]
    [InlineData("string_agg(COALESCE(v,'ok'::mood), ',' ORDER BY id)", "sad,happy,ok")]
    [InlineData("string_agg(CASE WHEN id = 3 THEN 'ok'::mood ELSE v END, ',' ORDER BY id)", "sad,happy,ok")]
    [InlineData("string_agg(LEAST(v,'ok'::mood), ',' ORDER BY id)", "sad,ok,ok")]
    [InlineData("string_agg(GREATEST(v,'ok'::mood), ',' ORDER BY id)", "ok,happy,ok")]
    [InlineData("string_agg(NULLIF(v,'sad'), ',' ORDER BY id)", "happy")]
    [InlineData("string_agg((SELECT v), ',' ORDER BY id)", "sad,happy")]
    [InlineData("string_agg(v::feeling, ',' ORDER BY id)", "sad,happy")]
    [InlineData("string_agg(echo(v), ',' ORDER BY id)", "sad,happy")]
    [InlineData("listagg(v, ',') WITHIN GROUP (ORDER BY id)", "sad,happy")] // No PostgreSQL LISTAGG.
    public async Task Query_StringAggregate_ShouldUseLabels(string expression, string expected)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        var rows = await RowsAsync(session, $"SELECT {expression} FROM t");

        rows.Single().Single().ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered, distinct, filtered and window aggregates retain enum ordering keys")]
    public async Task Query_AggregateModifiers_ShouldConvertOnlyArguments()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);
        await ExecuteAsync(session, "INSERT INTO t VALUES(4,'sad')");

        // PostgreSQL 16.15 gives the same prefixes with explicit label casts.
        // DISTINCT v::text ORDER BY v is 42P10 there. Selecting DISTINCT v
        // first and then aggregating v::text ORDER BY v gives sad,happy.
        var distinct = await RowsAsync(session, "SELECT string_agg(DISTINCT v, ','), string_agg(DISTINCT v, ',' ORDER BY v) FROM t");
        var window = await RowsAsync(session, """
            SELECT string_agg(v, ',') OVER (ORDER BY id),
                   string_agg('a', v) FILTER (WHERE id < 4) OVER (ORDER BY id)
            FROM t ORDER BY id
            """);
        var partition = await RowsAsync(session, "SELECT string_agg(v, ',') OVER () FROM t");
        var groups = await RowsAsync(session, "SELECT string_agg(v, ',' ORDER BY v) FROM t GROUP BY GROUPING SETS (())");

        distinct.Single()[0].ShouldBeOneOf("happy,sad", "sad,happy");
        distinct.Single()[1].ShouldBe("sad,happy");
        window.ShouldBe([["sad", "a"], ["sad,happy", "ahappya"], ["sad,happy", "ahappyaa"], ["sad,happy,sad", "ahappyaa"]]);
        partition.ShouldBe([["sad,happy,sad"], ["sad,happy,sad"], ["sad,happy,sad"], ["sad,happy,sad"]]);
        groups.Single().Single().ShouldBe("sad,sad,happy");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT keeps case-sensitive enum identity under a case-insensitive text collation")]
    public async Task Query_DistinctLabels_ShouldRetainEnumEquality()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("enum");
        builder.AddDatabase("db", database => database.DefaultCollation = Collation.CaseInsensitive);
        await using var engine = await builder.BuildAsync();
        var db = await engine.OpenDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TYPE letter AS ENUM ('a','A')");
        await ExecuteAsync(session, "CREATE TABLE letters(v letter)");
        await ExecuteAsync(session, "INSERT INTO letters VALUES ('A'),('a'),('a')");

        var rows = await RowsAsync(session, """
            SELECT string_agg(DISTINCT v, ',' ORDER BY v), count(DISTINCT v),
                   count(DISTINCT v::text COLLATE case_insensitive)
            FROM letters
            """);

        rows.ShouldBe([["a,A", 2L, 1L]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered aggregation omits the first sorted delimiter at the length limit")]
    public async Task Query_DifferentDelimiterLengths_ShouldCheckSortedLength()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        var rows = await RowsAsync(session, """
            SELECT length(string_agg(lpad('a',524286,'a'), v ORDER BY id DESC)) FROM t WHERE id < 3
            """);

        // The first row in sort order omits 'happy' and the second contributes 'sad'.
        rows.Single().Single().ShouldBe(1_048_575L);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL JSON contexts parse labels while constructors quote them")]
    public async Task Query_JsonDocumentLabel_ShouldRespectContext()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, """CREATE TYPE token AS ENUM ('{"x":1}','abc')""");

        var rows = await RowsAsync(session, """
            SELECT v IS JSON OBJECT WITH UNIQUE KEYS, json_value(v,'$.x'), to_json(v),
                   json_value('[]', '$x' PASSING 'abc'::token AS x), j.x
            FROM (VALUES ('{"x":1}'::token)) t(v),
                 JSON_TABLE(v, '$' COLUMNS (x INT PATH '$.x')) j
            """);

        rows.ShouldBe([[true, "1", "\"{\\\"x\\\":1}\"", "abc", 1]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSON arrows use enum keys for JSON and JSONB")]
    [InlineData("json")]
    [InlineData("jsonb")]
    public async Task Query_JsonKeys_ShouldDistinguishMissingNullAndStrings(string type)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);
        const string document = """'{"sad":1,"happy":"yes"}'""";

        var rows = await RowsAsync(session, $$"""
            SELECT {{document}}::{{type}} -> v, {{document}}::{{type}} ->> v,
                   {{document}}::{{type}} ->> COALESCE(v,'sad'::mood), '{"a":1}'::{{type}} -> v,
                   '{"a":1}'::{{type}} ->> v, '{"sad":1}'::jsonb ? v::feeling
            FROM t ORDER BY id
            """);

        // PostgreSQL 16.15 reports 42883 without ::text. With it the rows
        // are (1,1,1,NULL,NULL,true), ("yes",yes,yes,NULL,NULL,false), (NULL,NULL,1,NULL,NULL,NULL).
        object Json(string text) => type == "json" ? text : Encoding.UTF8.GetBytes(text);
        rows.ShouldBe([[Json("1"), "1", "1", null, null, true], [Json("\"yes\""), "yes", "yes", null, null, false],
            [null, null, "1", null, null, null]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum labels work in scalar calls, predicates and constructors")]
    public async Task Query_TextExpressions_ShouldKeepNullAndLabelSemantics()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        var rows = await RowsAsync(session, """
            SELECT upper(v), length(v), v || 'x', v LIKE 'h%', v ILIKE 'H%', v SIMILAR TO 'h%',
                   v ~ '^h', 'sad' ~ v, concat_ws(v,'a','b'), v IS JSON, v BETWEEN 'sad' AND 'ok',
                   to_json(v), json_object(v VALUE 1)
            FROM t WHERE v IS NOT NULL ORDER BY id
            """);

        // PostgreSQL 16.15 accepts ||, BETWEEN, TO_JSON and JSON_OBJECT
        // directly, yielding the corresponding cells below. The other calls
        // require ::text (42883, or 42804 for IS JSON).
        rows.ShouldBe([
            ["SAD", 3L, "sadx", false, false, false, false, true, "asadb", false, true, "\"sad\"", "{\"sad\" : 1}"],
            ["HAPPY", 5L, "happyx", true, true, true, true, false, "ahappyb", false, false, "\"happy\"", "{\"happy\" : 1}"]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Text domains check the label before SQL function dispatch")]
    public async Task Query_DomainParameters_ShouldApplyConstraintsToLabels()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);
        await ExecuteAsync(session, "CREATE DOMAIN word AS TEXT CHECK (VALUE <> 'ok')");
        await ExecuteAsync(session, "CREATE FUNCTION label_text(x TEXT) RETURNS TEXT RETURN x");
        await ExecuteAsync(session, "CREATE FUNCTION return_label(x mood) RETURNS TEXT RETURN x");
        await ExecuteAsync(session, "CREATE FUNCTION checked_text(x word) RETURNS TEXT RETURN x");
        await ExecuteAsync(session, "CREATE FUNCTION labels(x word) RETURNS SETOF TEXT LANGUAGE SQL BEGIN ATOMIC SELECT x; END");

        var rows = await RowsAsync(session, """
            SELECT label_text(v) = 'happy'::text, checked_text(echo(v)), u.x, return_label(v)
            FROM t, labels(v::feeling) u(x) ORDER BY id
            """);
        var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, "SELECT checked_text('ok'::mood)"));

        // PostgreSQL 16.15 needs the explicit cast for these parameter types.
        // Its return_label(v) already yields sad, happy, NULL.
        rows.ShouldBe([[false, "sad", "sad", "sad"], [true, "happy", "happy", "happy"], [null, null, null, null]]);
        error.Diagnostics.Single().Code.ShouldBe("CS03038");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Text concatenation uses enum labels and canonical JSONB")]
    public async Task Query_ConcatEnum_ShouldUseLabels()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        var rows = await RowsAsync(session, """
            SELECT '["sad"]'::jsonb || v, v || '["sad"]'::jsonb, v || v FROM t ORDER BY id
            """);

        // PostgreSQL 16.15 gives 42883 without ::text and these rows with it.
        rows.ShouldBe([["[\"sad\"]sad", "sad[\"sad\"]", "sadsad"],
            ["[\"sad\"]happy", "happy[\"sad\"]", "happyhappy"], [null, null, null]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Unconverted arguments cannot cross a text result boundary")]
    public void Evaluate_UnconvertedEnum_ShouldNameTheConsumer()
    {
        // Supply the internal result directly to exercise the backstop without
        // depending on a bug in the binder to reach it.
        var label = SqlEnumDefinition.Create("mood", ["sad"]).Find("sad")!;
        var function = new SqlStringAggregateFunction("STRING_AGG", delimiter: true);

        var argument = Should.Throw<DatabaseException>(() => SqlValue.FromArgument(label, function, 1));
        var key = Should.Throw<DatabaseException>(() => SqlJsonAccess.Extract("{}", label, DatabaseType.Json, asText: true, isIndex: false));

        argument.Diagnostics.Single().Code.ShouldBe("CS02055");
        argument.Message.ShouldContain("STRING_AGG");
        key.Diagnostics.Single().Code.ShouldBe("CS02055");
        key.Message.ShouldContain("->>");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A raw enum returned as text is a named SQL error")]
    public async Task Query_UndeclaredEnumResult_ShouldNameTheExpression()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("enum");
        builder.Functions.Add(new ForwardArgument("as_label", SqlType.Text));
        builder.Functions.Add(new ForwardArgument("invalid_label", SqlType.Any));
        await using var engine = await builder.BuildAsync();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        var rows = await RowsAsync(session, "SELECT as_label(v) = 'happy'::text FROM t ORDER BY id");
        var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, "SELECT invalid_label(v) FROM t"));

        rows.ShouldBe([[false], [true], [null]]);
        error.Diagnostics.Single().Code.ShouldBe("CS02055");
        error.Message.ShouldContain("invalid_label");
        error.Message.ShouldContain("mood");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum identity survives merged columns and window defaults")]
    public async Task Query_MergedAndWindowValues_ShouldKeepEnumIdentity()
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);
        await ExecuteAsync(session, "CREATE TABLE u(v feeling)");
        await ExecuteAsync(session, "INSERT INTO u VALUES ('sad'),('happy')");

        var merged = await RowsAsync(session, "SELECT string_agg(v, ',' ORDER BY v) FROM t JOIN u USING (v)");
        var window = await RowsAsync(session, """
            SELECT lag(v,1,'ok') OVER (ORDER BY id) < 'happy',
                   '{"ok":1,"sad":2}'::jsonb ->> lag(v,1,'ok') OVER (ORDER BY id)
            FROM t ORDER BY id
            """);

        merged.ShouldBe([["sad,happy"]]);
        window.ShouldBe([[true, "1"], [true, "2"], [false, null]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Enum operands without a scalar text interpretation fail during binding")]
    // PostgreSQL 16.15 rejects COLLATE on an enum with 42804 and the
    // JSONB operators with a single enum in these positions with 42883.
    [InlineData("v COLLATE binary", "CS02055")]
    [InlineData("'{}'::jsonb ?| v", "CS02055")]
    [InlineData("'{}'::jsonb ?& v", "CS02055")]
    [InlineData("'{}'::jsonb @> v", "CS02055")]
    [InlineData("'{}'::jsonb - v", "CS02055")]
    [InlineData("'{}'::jsonb #> v", "CS00003")]
    [InlineData("'{}'::jsonb #>> v", "CS00003")]
    [InlineData("'{}'::jsonb #- v", "CS02003")]
    public async Task Plan_NonTextOperand_ShouldRefuse(string expression, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("enum", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, $"EXPLAIN SELECT {expression} FROM t"));

        error.Diagnostics.First().Code.ShouldBe(code);
    }

    private sealed class ForwardArgument : SqlScalarFunction
    {
        internal ForwardArgument(string name, SqlType parameter) : base(name, [parameter], SqlType.Text) { }

        protected override SqlValue InvokeCore(scoped in SqlArguments arguments) => arguments[0];
    }
}

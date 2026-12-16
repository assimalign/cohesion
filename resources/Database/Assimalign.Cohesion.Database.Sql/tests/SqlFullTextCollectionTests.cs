using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises text search alongside collections and enum types through the SQL session.
/// </summary>
public sealed class SqlFullTextCollectionTests
{
    /// <summary>
    /// Replays the seeded PostgreSQL 16.15 fixture, including intentional dialect differences.
    /// </summary>
    /// <returns>The asynchronous replay.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Seeded collection and text search expressions match PostgreSQL or a documented refusal")]
    public async Task ExecuteAsync_SeededExpressions_ShouldMatchReference()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TYPE token_label AS ENUM ('cat','dog','fox','red','blue','bird','stone','cloud','oak','lake','moon','rain')");
        await ReplayAsync(session, "FullTextCollectionsPostgres16_15.tsv", 432);
    }

    /// <summary>
    /// Checks five enum expressions in every search function and operator position.
    /// PostgreSQL evaluates the same input cast to text wherever Cohesion accepts the enum.
    /// </summary>
    /// <returns>The asynchronous replay.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Enum search inputs match PostgreSQL label analysis or the declared SQL refusal")]
    public async Task ExecuteAsync_EnumSearchPositions_ShouldMatchReference()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TYPE token_label AS ENUM ('Cats','Running','english','simple')");
        await ExecuteAsync(session, "CREATE DOMAIN token_domain AS token_label");
        await ExecuteAsync(session, "CREATE TABLE words(id INT, term token_label, label token_domain)");
        await ExecuteAsync(session, "INSERT INTO words VALUES (1,'Cats','Running'), (2,'Running','Cats'), (3,'english','simple')");

        await ReplayAsync(session, "FullTextEnumsPostgres16_15.tsv", 255);
    }

    private static async Task ReplayAsync(SqlDatabaseSession session, string fixture, int expectedCount, [CallerFilePath] string file = "")
    {
        var seen = new HashSet<string>();
        var failures = new List<string>();

        foreach (string line in File.ReadLines(Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", fixture)))
        {
            var fields = line.Split('\t');
            string sql = fields[0], postgres = fields[1];
            seen.Add(sql).ShouldBeTrue(sql);
            string expected = fields[2] != "-" ? fields[2] : postgres == "!42883" ? "!CS01006" : postgres;
            string actual;
            try
            {
                var value = (await RowsAsync(session, sql)).Single().Single();
                actual = value switch { null => "NULL", true => "true", false => "false", _ => value.ToString()! };
            }
            catch (DatabaseException error)
            {
                (error.GetBaseException() is System.InvalidCastException).ShouldBeFalse(sql);
                actual = "!" + error.Diagnostics.FirstOrDefault()?.Code;
            }
            if (actual != expected) { failures.Add($"{sql} expected {expected}, got {actual}"); }
        }

        failures.ShouldBeEmpty();
        seen.Count.ShouldBe(expectedCount);
    }

    /// <summary>
    /// Checks both result types and values across repeated executions of one cached statement.
    /// </summary>
    /// <returns>The asynchronous check.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Cached overlap and conjunction return distinct metadata and values")]
    public async Task ExecuteAsync_SharedOperator_ShouldRebindBothSignatures()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE terms(a INT[], b INT[], x TEXT, y TEXT)");
        await ExecuteAsync(session, "INSERT INTO terms VALUES(ARRAY[1,2],ARRAY[2],'cat','dog')");
        const string sql = "SELECT a && b, to_tsquery(x) && to_tsquery(y) FROM terms";
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        for (int i = 0; i < 2; i++)
        {
            await using var result = (await ExecuteAsync(session, sql)).ShouldBeAssignableTo<DatabaseResultSet>();
            result.Columns[0].Type.ShouldBe(DatabaseType.Boolean);
            result.Columns[1].Type.ShouldBe(DatabaseType.String);
            int count = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                row.GetValue(0).ShouldBe(true);
                row.GetValue(1).ShouldBe("'cat' & 'dog'");
                count++;
            }
            count.ShouldBe(1);
        }
        hits.ShouldBe([false, true]);
    }

    /// <summary>
    /// Verifies both forms in projected values, nested expressions and a posting scan.
    /// </summary>
    /// <returns>The asynchronous check.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Overlap, query combination and concatenation stay distinct through planning")]
    public async Task ExecuteAsync_Operators_ShouldKeepTheirTypes()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // PostgreSQL 16.15 returns [1, 2] for the JSONB pair. Cohesion concatenates the canonical text.
        (await RowsAsync(session, "SELECT (ARRAY[1] || ARRAY[2])::text, JSONB '[1]' || JSONB '[2]', tsquery 'cat' || tsquery 'dog', -2, 1<<2"))
            .Single().ShouldBe(["{1,2}", "[1][2]", "'cat' | 'dog'", -2L, 4]);
        (await RowsAsync(session, "SELECT (SELECT to_tsquery('cat')) && q, a && ARRAY[1] FROM (SELECT to_tsquery('dog') AS q, ARRAY[1] AS a) t"))
            .Single().ShouldBe(["'cat' & 'dog'", true]);
        (await RowsAsync(session, "SELECT NULL::tsquery && to_tsquery('cat'), NULL::int[] && ARRAY[1]")).Single().ShouldBe([null, null]);
        (await RowsAsync(session, "SELECT q && to_tsquery('dog') FROM (SELECT to_tsquery('cat') AS q) t GROUP BY q"))
            .Single().Single().ShouldBe("'cat' & 'dog'");
        (await RowsAsync(session, "SELECT COALESCE(NULL::tsquery, to_tsquery('cat')) && (CASE WHEN TRUE THEN tsquery 'dog' END)"))
            .Single().Single().ShouldBe("'cat' & 'dog'");
        // PostgreSQL 16.15 infers a query for the untyped literal and accepts explicit text conversions in collections.
        (await RowsAsync(session, "SELECT tsquery 'cat' && 'dog', (ARRAY[tsquery 'cat'::text])::text, to_jsonb(tsquery 'cat'::text)::text"))
            .Single().ShouldBe(["'cat' & 'dog'", "{'cat'}", "\"'cat'\""]);
        // PostgreSQL 16.15 coerces numeric array weights to REAL and returns 0.06079271.
        (await RowsAsync(session, "SELECT ts_rank(ARRAY[0.1,0.2,0.4,1],tsvector 'cat:1',tsquery 'cat')"))
            .Single().Single().ShouldBe(0.06079271f);
        await ExecuteAsync(session, "CREATE TABLE docs(id INT, body TEXT, tags TEXT[])");
        await ExecuteAsync(session, "INSERT INTO docs VALUES(1,'cat dog',ARRAY['red']),(2,'cat',ARRAY['red']),(3,'cat dog',ARRAY['blue'])");
        await ExecuteAsync(session, "CREATE INDEX words ON docs USING FULLTEXT(body)");
        const string sql = "SELECT id FROM docs WHERE to_tsvector(body) @@ (to_tsquery('cat') && to_tsquery('dog')) AND tags && ARRAY['red']";
        (await RowsAsync(session, sql)).Single().Single().ShouldBe(1);
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        (await RowsAsync(session, "EXPLAIN " + sql)).SelectMany(row => row).ShouldContain("FullTextIndexScan");
    }

    /// <summary>
    /// Verifies that the proof for a matching partial index renders both uses of the operator.
    /// </summary>
    /// <returns>The asynchronous check.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - EXPLAIN renders overlap and query conjunction in partial index proofs")]
    public async Task ExecuteAsync_PartialPredicate_ShouldRenderBothOperators()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE docs(id INT, body TEXT, tags TEXT[])");
        await ExecuteAsync(session, "INSERT INTO docs VALUES(1,'cat dog',ARRAY['red']),(2,'cat',ARRAY['red'])");
        const string predicate = "tags && ARRAY['red'] AND to_tsvector(body) @@ (to_tsquery('cat') && to_tsquery('dog'))";
        await ExecuteAsync(session, "CREATE INDEX limited ON docs(id) WHERE " + predicate);
        const string sql = "SELECT id FROM docs WHERE id=1 AND " + predicate;
        (await RowsAsync(session, sql)).Single().Single().ShouldBe(1);
        session.LastStatementMetrics!.AccessPath.ShouldBe("seek:limited");
        var proof = string.Join(" ", (await RowsAsync(session, "EXPLAIN " + sql)).SelectMany(row => row));
        proof.ShouldContain("implied_by=");
        proof.ShouldContain("tags && ARRAY");
        proof.ShouldContain("TO_TSQUERY('cat') && TO_TSQUERY('dog')");
    }

    /// <summary>
    /// Checks label analysis against PostgreSQL with the enum input cast to text.
    /// </summary>
    /// <param name="sql">The expression to evaluate without a cast to text.</param>
    /// <param name="expected">The search value or SQL NULL.</param>
    /// <returns>The asynchronous check.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Search functions analyze enum labels and propagate NULL")]
    [InlineData("SELECT to_tsvector(NULL::mood)", null)]
    [InlineData("SELECT to_tsquery(state) FROM items", "'dog'")]
    [InlineData("SELECT websearch_to_tsquery(state) FROM items", "'dog'")]
    [InlineData("SELECT phraseto_tsquery(enum_first(NULL::mood))", "'cat'")]
    public async Task ExecuteAsync_EnumInput_ShouldAnalyzeLabel(string sql, string? expected)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TYPE mood AS ENUM ('cat','dog')");
        await ExecuteAsync(session, "CREATE TABLE items(state mood)");
        await ExecuteAsync(session, "INSERT INTO items VALUES ('dog')");

        var rows = await RowsAsync(session, sql);

        rows.Single().Single().ShouldBe(expected);
    }

    /// <summary>
    /// Checks refusal before execution, even for typed nulls and empty inputs.
    /// </summary>
    /// <param name="sql">The statement to bind.</param>
    /// <param name="code">The expected SQL diagnostic.</param>
    /// <returns>The asynchronous check.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Invalid search inputs and collection elements report SQL diagnostics")]
    // PostgreSQL 16.15 has no matching operator or function (42883).
    [InlineData("SELECT ARRAY[1] && ARRAY[1::bigint]", "CS02055")]
    [InlineData("SELECT 1 && 2", "CS02055")]
    [InlineData("SELECT ARRAY[1] && 1", "CS02055")]
    [InlineData("SELECT NULL::tsquery && NULL::text[]", "CS01006")]
    [InlineData("SELECT 1 && tsquery 'cat'", "CS01006")]
    [InlineData("SELECT tsquery 'cat' && 1", "CS01006")]
    [InlineData("SELECT 1 WHERE tsquery 'cat' && 1", "CS01006")]
    [InlineData("SELECT 'dog'::text && tsquery 'cat'", "CS01006")]
    [InlineData("SELECT tsquery 'cat' && tsvector 'cat'", "CS01006")]
    [InlineData("SELECT to_tsvector(NULL::text[])", "CS01006")]
    [InlineData("SELECT -tsquery 'cat'", "CS02003")]
    // PostgreSQL 16.15 rejects a query in a Boolean position (42804).
    [InlineData("SELECT 1 WHERE tsquery 'cat' && tsquery 'dog'", "CS02003")]
    // PostgreSQL 16.15 accepts JSON and JSONB, returning 'cat':1 for either document.
    [InlineData("SELECT to_tsvector('\"cat\"'::json)", "CS01006")]
    [InlineData("SELECT to_tsvector(JSONB '\"cat\"')", "CS01006")]
    // PostgreSQL 16.15 collects these values, including NULL elements, and serializes search text in JSON.
    [InlineData("SELECT ARRAY[NULL::tsvector]", "CS05100")]
    [InlineData("SELECT ARRAY[coalesce(NULL::tsquery,tsquery 'cat')]", "CS05100")]
    [InlineData("SELECT to_jsonb(CASE WHEN FALSE THEN tsquery 'cat' END)", "CS05100")]
    [InlineData("SELECT ARRAY(SELECT tsquery 'cat')", "CS05100")]
    [InlineData("SELECT array_agg(NULL::tsquery) FROM items", "CS05100")]
    [InlineData("SELECT array_agg(to_tsquery(state)) FROM items GROUP BY GROUPING SETS (())", "CS05100")]
    [InlineData("SELECT jsonb_agg(to_tsvector(state)) FROM items GROUP BY GROUPING SETS (())", "CS05100")]
    [InlineData("SELECT jsonb_agg(to_tsquery(state)) OVER () FROM items", "CS05100")]
    [InlineData("SELECT json_array(q) FROM (SELECT to_tsquery(state) AS q FROM items) s GROUP BY q", "CS05100")]
    [InlineData("SELECT ARRAY[q] FROM (SELECT to_tsquery(state) AS q FROM items) s GROUP BY GROUPING SETS ((q),())", "CS05100")]
    [InlineData("SELECT array_agg(to_tsvector('cat')) OVER () FROM items", "CS05100")]
    [InlineData("SELECT to_json((SELECT tsquery 'cat'))", "CS05100")]
    [InlineData("SELECT to_jsonb(NULL::tsvector)", "CS05100")]
    [InlineData("SELECT json_array(NULL::tsquery)", "CS05100")]
    [InlineData("SELECT json_arrayagg(tsvector 'cat') FROM items", "CS05100")]
    [InlineData("SELECT json_objectagg('q' VALUE tsquery 'cat') FROM items", "CS05100")]
    [InlineData("SELECT jsonb_agg(q) FROM (SELECT to_tsquery('cat') AS q) t", "CS05100")]
    [InlineData("SELECT jsonb_object_agg('q',tsquery 'cat') FROM items", "CS05100")]
    // PostgreSQL 16.15 lacks the FULLTEXT access method (42704). Cohesion checks the key at CREATE INDEX.
    [InlineData("CREATE INDEX ix ON items USING FULLTEXT(tags)", "CS05103")]
    [InlineData("CREATE INDEX ix ON items USING FULLTEXT(doc)", "CS05103")]
    [InlineData("CREATE INDEX ix ON items USING FULLTEXT(state)", "CS05103")]
    public async Task ExecuteAsync_UnsupportedInputs_ShouldRefuse(string sql, string code)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TYPE mood AS ENUM ('cat','dog')");
        await ExecuteAsync(session, "CREATE TABLE items(tags TEXT[], doc JSONB, state mood)");

        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        failure.Diagnostics.ShouldContain(d => d.Code == code, failure.Message);
    }
}

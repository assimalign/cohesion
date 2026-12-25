using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed partial class DocumentQueryTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Paging: grouping, HAVING, DISTINCT and alias ordering precede the page")]
    public async Task Execute_Paging_ShouldFollowRelationalStagesAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await PutAsync(items, session, "d", "{\"name\":\"delta\",\"g\":\"a\",\"v\":1}");
        await PutAsync(items, session, "c", "{\"name\":\"gamma\",\"g\":\"b\",\"v\":1}");
        await PutAsync(items, session, "b", "{\"name\":\"beta\",\"g\":\"a\",\"v\":1}");
        await PutAsync(items, session, "a", "{\"name\":\"alpha\",\"g\":\"a\",\"v\":1}");

        // Act / Assert
        (await RowsAsync(session, "SELECT name AS n FROM items ORDER BY n LIMIT 1")).Single().GetValue(0).ShouldBe("alpha");
        var group = (await RowsAsync(session, "SELECT g, COUNT(*) AS n FROM items GROUP BY g LIMIT 1")).Single();
        group.GetValue(0).ShouldBe("a");
        group.GetValue(1).ShouldBe(3L);
        (await RowsAsync(session, "SELECT g FROM items GROUP BY g HAVING COUNT(*) > 1 OFFSET 1 LIMIT 1")).ShouldBeEmpty();
        (await RowsAsync(session, "SELECT DISTINCT g FROM items OFFSET 1 LIMIT 1")).Single().GetValue(0).ShouldBe("b");
        (await RowsAsync(session, "SELECT DISTINCT g FROM items ORDER BY g DESC LIMIT 1")).Single().GetValue(0).ShouldBe("b");
        (await RowsAsync(session, "SELECT COUNT(*) FROM items LIMIT 0")).ShouldBeEmpty();
        (await RowsAsync(session, "SELECT name FROM items OFFSET 100")).ShouldBeEmpty();
        (await RowsAsync(session, "SELECT name FROM items LIMIT 9223372036854775807")).Count.ShouldBe(4);
        (await RowsAsync(session, "SELECT name FROM items OFFSET 9223372036854775807 LIMIT 9223372036854775807")).ShouldBeEmpty();
        await session.ExecuteAsync("CREATE INDEX z ON items (g)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX a ON items (v)", cancellationToken: CancellationToken.None);
        (await RowsAsync(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES ORDER BY INDEX_NAME LIMIT 1")).Single().GetValue(0).ShouldBe("a");
        await using var explained = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN SELECT name AS n FROM items ORDER BY n LIMIT @n OFFSET 1",
            new Dictionary<string, object?> { ["n"] = 2 }, CancellationToken.None);
        await foreach (var row in explained.GetRowsAsync(CancellationToken.None))
        {
            if (row.GetInt32(0) == 0) { row.GetString(5).ShouldBe("filter=False; grouped=False; order_keys=1; limit=2; offset=1; ordering=name ASC; sort=retained; order_reason=leading_missing_not_rejected"); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Paging: tie pages concatenate identically before, during and after index use")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_PagesWithTies_ShouldPreserveIndexParityAsync(bool ordered)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        foreach (string id in new[] { "e", "c", "a", "d", "b" })
        {
            await PutAsync(items, session, id, "{\"g\":1}");
        }
        string query = "SELECT META().id AS id FROM items WHERE g = 1" + (ordered ? " ORDER BY g" : "");
        var full = (await RowsAsync(session, query)).Select(row => row.GetString(0)).ToArray();
        var original = new List<string?>();
        // Act / Assert
        for (int phase = 0; phase < 3; phase++)
        {
            var pages = new List<string?>();
            for (int offset = 0; offset < 6; offset += 2)
            {
                pages.AddRange((await RowsAsync(session, query + $" OFFSET {offset} LIMIT 2")).Select(row => row.GetString(0)));
            }
            pages.ShouldBe(full);
            if (phase == 0)
            {
                original.AddRange(pages);
                await session.ExecuteAsync("CREATE INDEX by_g ON items (g)", cancellationToken: CancellationToken.None);
                var plan = await PlanAsync(database, query + " LIMIT 2");
                if (ordered)
                {
                    var access = plan.Access.ShouldBeOfType<DocumentOrderingPath>();
                    access.Consumed.ShouldNotBeNull().Path.Index.Name.ShouldBe("by_g");
                    access.Consumed.Ordering.OrderPrefixKeys.ShouldBe(1);
                }
                else { plan.Access.ShouldBeOfType<DocumentIndexPath>().Index.Name.ShouldBe("by_g"); }
            }
            else
            {
                pages.ShouldBe(original);
                if (phase == 1) { await session.ExecuteAsync("DROP INDEX by_g ON items", cancellationToken: CancellationToken.None); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Paging: a page has the column types of its own rows")]
    [InlineData("", DatabaseType.Null, DatabaseType.Null)]
    [InlineData(" LIMIT 1", DatabaseType.Decimal, DatabaseType.Int64)]
    [InlineData(" OFFSET 1 LIMIT 1", DatabaseType.String, DatabaseType.String)]
    [InlineData(" LIMIT 0", DatabaseType.Null, DatabaseType.Null)]
    [InlineData(" OFFSET 100", DatabaseType.Null, DatabaseType.Null)]
    public async Task Execute_Pages_ShouldHaveTheTypesOfTheirRowsAsync(string page, DatabaseType type, DatabaseType integerType)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await PutAsync(items, session, "a", "{\"v\":1}");
        await PutAsync(items, session, "b", "{\"v\":\"x\"}");

        // Act / Assert
        await using var ordered = (DatabaseResultSet)await session.ExecuteAsync("SELECT v FROM items ORDER BY v" + page, cancellationToken: CancellationToken.None);
        ordered.Columns.Single().Type.ShouldBe(type);
        ordered.AffectedCount.ShouldBe(-1);
        await using var unordered = (DatabaseResultSet)await session.ExecuteAsync("SELECT v FROM items" + page, cancellationToken: CancellationToken.None);
        unordered.Columns.Single().Type.ShouldBe(type);
        await using var value = (DatabaseResultSet)await session.ExecuteAsync("SELECT VALUE v FROM items" + page, cancellationToken: CancellationToken.None);
        value.Columns.Single().Type.ShouldBe(type);

        // An integer beside a string is a decimal, because no column type says that it was an integer.
        await using var integer = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT CASE WHEN v = 1 THEN LENGTH('a') ELSE 'x' END AS n FROM items" + page, cancellationToken: CancellationToken.None);
        integer.Columns.Single().Type.ShouldBe(integerType);
        await foreach (var row in integer.GetRowsAsync(CancellationToken.None))
        {
            if (row.GetValue(0) is not string) { row.GetValue(0).ShouldBe(integerType == DatabaseType.Int64 ? 1L : 1m); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Paging: a page without rows keeps the types that the statement gives")]
    public async Task Execute_EmptyPages_ShouldKeepThePlannedTypesAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await PutAsync(items, session, "a", "{\"v\":1}");

        // Act
        await using var count = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*) FROM items LIMIT 0", cancellationToken: CancellationToken.None);
        await using var groups = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT v, COUNT(*) AS n FROM items WHERE FALSE GROUP BY v LIMIT 0", cancellationToken: CancellationToken.None);

        // Assert
        count.Columns.Single().Type.ShouldBe(DatabaseType.Int64);
        groups.Columns[1].Type.ShouldBe(DatabaseType.Int64);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Paging: a star over documents that are plain values has the types of the page")]
    public async Task Execute_StarOverPlainValues_ShouldHaveTheTypesOfThePageAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var roots = await session.CreateCollectionAsync("roots", CancellationToken.None);
        await PutAsync(roots, session, "a", "1");
        await PutAsync(roots, session, "b", "\"x\"");

        // Act
        await using var all = (DatabaseResultSet)await session.ExecuteAsync("SELECT * FROM roots", cancellationToken: CancellationToken.None);
        await using var page = (DatabaseResultSet)await session.ExecuteAsync("SELECT * FROM roots LIMIT 1", cancellationToken: CancellationToken.None);

        // Assert
        all.Columns.Single().Type.ShouldBe(DatabaseType.Null);
        page.Columns.Single().Type.ShouldBe(DatabaseType.Decimal);
    }

    public static IEnumerable<object?[]> InvalidPagingValues()
    {
        foreach (object? value in new object?[] { -1, 1.5m, "2", null, true, double.NaN, double.PositiveInfinity,
            double.NegativeInfinity, double.Epsilon, -double.Epsilon, float.Epsilon, 1.0000000000000002d, 1.0000001f,
            9223372036854775808d, 9223372036854775808f, decimal.MaxValue, ulong.MaxValue, new object(), default(JsonElement) })
        { yield return [value]; }
        foreach (string json in new[] { "9223372036854775808", "1e999", "1.5", "null", "true", "[1]", "{}", "\"2\"" })
        {
            using var document = JsonDocument.Parse(json);
            yield return [document.RootElement.Clone()];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Paging: all invalid parameters fail planning with the parser count diagnostic")]
    [MemberData(nameof(InvalidPagingValues))]
    public async Task Plan_InvalidPagingParameter_ShouldUseLocatedOql0007Async(object? value)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        var parameters = new Dictionary<string, object?> { ["n"] = value };
        foreach (string source in new[] { "absent", "COHESION_SCHEMA.INDEXES" })
        {
            foreach (string clause in new[] { "LIMIT", "OFFSET" })
            {
                string query = $"SELECT * FROM {source} {clause} @n";
                var parsed = new OqlQueryParser().Parse($"SELECT * FROM c {clause} -1");
                // Act: absent collection proves count validation precedes collection resolution or reads.
                var error = await Should.ThrowAsync<DatabaseException>(async () =>
                    await DocumentPlanTestHelper.PlanAsync(database, query, parameters, CancellationToken.None));
                // Assert
                var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Code.ShouldBe("CD00007");
                diagnostic.Start.ShouldBe(query.Length - 2);
                diagnostic.End.ShouldBe(query.Length);
                diagnostic.Message.ShouldBe(parsed.Diagnostics.Single().Message);
                error.Message.ShouldBe(diagnostic.Message);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Paging: integral CLR and JSON parameters execute")]
    [InlineData(1)]
    [InlineData(1L)]
    [InlineData(2147483648L)]
    [InlineData(long.MaxValue)]
    public async Task Execute_IntegralPagingParameters_ShouldAcceptNormalizedValuesAsync(long value)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await PutAsync(items, session, "a", "{}");
        using var json = JsonDocument.Parse(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Act / Assert
        foreach (object count in new object[] { value, (decimal)value, json.RootElement, 1, 1d, 1f })
        {
            (await RowsAsync(session, "SELECT * FROM items LIMIT @n", new Dictionary<string, object?> { ["n"] = count })).Count.ShouldBe(1);
        }
        using var integralDecimal = JsonDocument.Parse("1.0");
        (await RowsAsync(session, "SELECT * FROM items LIMIT @n", new Dictionary<string, object?> { ["n"] = integralDecimal.RootElement })).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Paging: input validation, EXPLAIN and direct AST planning cannot bypass counts")]
    public async Task Plan_PagingOnEverySeam_ShouldValidateBeforeReadingAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("items", CancellationToken.None);
        const string query = "SELECT * FROM items LIMIT @n";
        // Act / Assert
        var missing = await Should.ThrowAsync<DatabaseException>(async () => await PlanAsync(database, query));
        missing.Diagnostics.Single().Code.ShouldBe("CD01005");
        missing.Diagnostics.Single().Start.ShouldBe(query.Length - 2);
        missing.Message.ShouldBe("OQL parameter 'n' has no value.");
        var bad = new Dictionary<string, object?> { ["n"] = double.NaN };
        var execute = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, bad, CancellationToken.None));
        execute.Diagnostics.Single().Code.ShouldBe("CD00007");
        var explain = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("EXPLAIN " + query, bad, CancellationToken.None));
        explain.Diagnostics.Single().Code.ShouldBe("CD00007");
        var select = new OqlSelectExpression("items", null, [new(new OqlStarExpression(), null)], null, [], null, [], false, false,
            new OqlBinaryExpression(new OqlLiteralExpression(1), "+", new OqlLiteralExpression(1)));
        Should.Throw<DatabaseException>(() => DocumentPlanner.CreateLogicalPlan(select)).Diagnostics.Single().Code.ShouldBe("CD00007");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Paging: INSERT and UPSERT SELECT consume only the final page")]
    public async Task Execute_WriteSelectPaging_ShouldWriteOnlyPageAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE COLLECTION items", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE COLLECTION copies", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a', 1), ('b', 2), ('c', 3)", cancellationToken: CancellationToken.None);
        // Act / Assert
        foreach (string verb in new[] { "INSERT", "UPSERT" })
        {
            string statement = $"{verb} INTO copies (KEY id) SELECT META().id AS id FROM items ORDER BY id OFFSET 1 LIMIT 1";
            await using var explain = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN " + statement, cancellationToken: CancellationToken.None);
            bool sourceDescribed = false;
            await foreach (var row in explain.GetRowsAsync(CancellationToken.None))
            {
                if (row.GetString(2) == "Select")
                {
                    row.GetString(5).ShouldBe("filter=False; grouped=False; order_keys=1; limit=1; offset=1; ordering=META().id ASC; sort=elided");
                    sourceDescribed = true;
                }
            }
            sourceDescribed.ShouldBeTrue();
            var result = await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
            result.AffectedCount.ShouldBe(1);
            (await RowsAsync(session, "SELECT id FROM copies")).Single().GetValue(0).ShouldBe("b");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Paging: fixed-type projections stop unsorted reads after the page")]
    public async Task Execute_UnsortedFixedProjection_ShouldStopBeforeUnusedPredicateAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await PutAsync(items, session, "a", "{\"v\":1}");
        await PutAsync(items, session, "b", "{\"v\":0}");
        // Act / Assert: reading the second row would divide by zero.
        (await RowsAsync(session, "SELECT {'v': v} AS obj FROM items WHERE 1 / v > 0 LIMIT 1")).Count.ShouldBe(1);
        (await RowsAsync(session, "SELECT 1 FROM items WHERE 1 / v > 0 LIMIT 0")).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Paging: fixed result types stop before unused predicates for zero and one row")]
    [InlineData("LENGTH('a')", DatabaseType.Int64, 1L)]
    [InlineData("LENGTH(v)", DatabaseType.Int64, null)]
    [InlineData("UPPER('a')", DatabaseType.String, "A")]
    [InlineData("ABS(-1)", DatabaseType.Decimal, 1)]
    [InlineData("-1", DatabaseType.Decimal, -1)]
    [InlineData("+1", DatabaseType.Decimal, 1)]
    [InlineData("-LENGTH('a')", DatabaseType.Decimal, -1)]
    [InlineData("NOT FALSE", DatabaseType.Boolean, true)]
    [InlineData("1 + 1", DatabaseType.Decimal, 2)]
    [InlineData("LENGTH('a') + LENGTH('a')", DatabaseType.Decimal, 2)]
    [InlineData("v > 0", DatabaseType.Boolean, true)]
    [InlineData("v IS VALUED", DatabaseType.Boolean, true)]
    [InlineData("v IN (1, 2)", DatabaseType.Boolean, true)]
    [InlineData("v BETWEEN 1 AND 2", DatabaseType.Boolean, true)]
    [InlineData("'a' LIKE 'a'", DatabaseType.Boolean, true)]
    [InlineData("META().id", DatabaseType.String, "a")]
    [InlineData("NULL", DatabaseType.Null, null)]
    [InlineData("MISSING", DatabaseType.Null, null)]
    public async Task Execute_UnsortedStaticType_ShouldStopBeforeUnusedPredicateAsync(string projection, DatabaseType type, object? expected)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("paging", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await PutAsync(items, session, "a", "{\"v\":1}");
        await PutAsync(items, session, "b", "{\"v\":0}");

        // Act / Assert: LIMIT 0 reads no predicate; LIMIT 1 never evaluates the second row.
        foreach (int limit in new[] { 0, 1 })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                $"SELECT {projection} FROM items WHERE 1 / v > 0 LIMIT {limit}", cancellationToken: CancellationToken.None);
            result.Columns.ShouldHaveSingleItem().Type.ShouldBe(type);
            var rows = new List<DatabaseRow>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row); }
            rows.Count.ShouldBe(limit);
            if (limit == 1) { rows[0].GetValue(0).ShouldBe(expected is int integer ? (decimal)integer : expected); }
        }
    }
}

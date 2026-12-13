using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Predicate outcomes replayed on PostgreSQL 16.15 in a UTF-8 database.</summary>
public sealed class SqlJsonUniqueKeysTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - IS JSON checks decoded keys independently in each object")]
    [InlineData("null", "SCALAR", true)]
    [InlineData("true", "SCALAR", true)]
    [InlineData("false", "SCALAR", true)]
    [InlineData("[1]", "ARRAY", true)]
    [InlineData("{\"a\":0,\"a\":1}", "OBJECT", false)]
    [InlineData("[{\"x\":{\"a\":0,\"\\u0061\":1}}]", "ARRAY", false)]
    [InlineData("{\"😀\":0,\"\\ud83d\\ude00\":1}", "OBJECT", false)]
    [InlineData("{\"x\":[{\"x\":1},{\"x\":2}]}", "OBJECT", true)]
    [InlineData("{\"A\":1,\"a\":2}", "OBJECT", true)]
    public async Task Evaluate_UniqueKeysByType_ShouldMatchPostgresAsync(string document, string kind, bool unique)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("json", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // Act / Assert
        foreach (string type in new[] { "TEXT", "JSON", "JSONB" })
        {
            string operand = $"'{document}'::{type}";
            string wrongKind = kind == "OBJECT" ? "ARRAY" : "OBJECT";
            var rows = await SqlPredicateExecutionTests.RowsAsync(session,
                $"SELECT {operand} IS JSON WITH UNIQUE KEYS, {operand} IS JSON {kind} WITH UNIQUE KEYS, " +
                $"{operand} IS NOT JSON {kind} WITH UNIQUE KEYS, {operand} IS JSON {kind} WITHOUT UNIQUE KEYS, " +
                $"{operand} IS JSON {wrongKind} WITH UNIQUE KEYS, NULL::{type} IS JSON WITH UNIQUE KEYS, " +
                $"NULL::{type} IS NOT JSON WITHOUT UNIQUE KEYS");
            bool expected = type == "JSONB" || unique;
            rows.ShouldHaveSingleItem().ShouldBe(new object?[] { expected, expected, !expected, true, false, null, null });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - WITH UNIQUE KEYS validates Unicode in keys and scalar values")]
    [InlineData("\"\\u0000\"", false)]
    [InlineData("{\"\\u0000\":true}", false)]
    [InlineData("{\"a\":\"\\uD800\"}", false)]
    [InlineData("{\"\\uDE00\":1}", false)]
    [InlineData("{\"a\":\"\\uD83D\\uDE00\"}", true)]
    [InlineData("{\"a\":\"\\\\u0000\"}", true)]
    public async Task Evaluate_EscapedTextAndJson_ShouldValidateDecodedScalarsAsync(string document, bool unique)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("json", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // Act / Assert
        foreach (string type in new[] { "TEXT", "JSON" })
        {
            string operand = $"'{document}'::{type}";
            (await SqlPredicateExecutionTests.RowsAsync(session,
                $"SELECT {operand} IS JSON WITH UNIQUE KEYS, {operand} IS JSON WITHOUT UNIQUE KEYS"))
                .ShouldHaveSingleItem().ShouldBe(new object?[] { unique, true });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - GROUP BY distinguishes both IS JSON predicates")]
    public async Task GroupBy_UniqueKeys_ShouldKeepDistinctPredicateShapesAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("json", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE docs(doc JSON)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO docs VALUES ('{}'), ('{\"a\":1,\"a\":2}')");
        // Act
        var groups = await SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT doc IS JSON, doc IS JSON WITH UNIQUE KEYS, COUNT(*) FROM docs " +
            "GROUP BY doc IS JSON, doc IS JSON WITH UNIQUE KEYS ORDER BY 2");
        // Assert
        groups.ShouldBe(new object?[][] { [true, false, 1L], [true, true, 1L] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - WITH UNIQUE KEYS observes the document depth and linear allocation bounds")]
    public void Evaluate_UniqueKeys_ShouldBoundDepthAndAllocation()
    {
        // Arrange
        const int depth = 128;
        string nested = new string('[', depth) + "1" + new string(']', depth);
        string wide = "{" + string.Join(",", Enumerable.Range(0, 4096).Select(number => $"\"key{number}\":0")) + "}";
        // Act
        SqlJsonAccess.IsJson(wide, SqlJsonKind.Object, withUniqueKeys: true).ShouldBeTrue();
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool answer = SqlJsonAccess.IsJson(wide, SqlJsonKind.Object, withUniqueKeys: true);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        // Assert
        answer.ShouldBeTrue();
        bytes.ShouldBeLessThan(24L * wide.Length);
        SqlJsonAccess.IsJson(nested, SqlJsonKind.Array, withUniqueKeys: true).ShouldBeTrue();
        SqlJsonAccess.IsJson("[" + nested + "]", SqlJsonKind.Array, withUniqueKeys: true).ShouldBeFalse();
        foreach (string malformed in new[] { "", "{\"a\":}", "[1,]", "1 2", "\"unterminated", "\"\uD800\"" })
        { SqlJsonAccess.IsJson(malformed, SqlJsonKind.Value, withUniqueKeys: true).ShouldBeFalse(); }
    }
}

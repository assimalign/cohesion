using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

/// <summary>
/// Checks the collections exposed by parsed GQL statements and their allocation cost.
/// </summary>
public sealed class GqlSyntaxListTests
{
    private const string reflectionReason = "The walk needs all syntax properties and collection interfaces in the untrimmed test host.";
    private readonly ITestOutputHelper _output;

    public GqlSyntaxListTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Every collection of a parsed statement rejects edits, including incomplete input (#2269)")]
    [RequiresUnreferencedCode(reflectionReason)]
    public void Parse_TreesAndPrefixes_ShouldExposeOnlyReadOnlyCollections()
    {
        // Arrange
        var parser = new GqlQueryParser(allowCustomFunctions: true);
        const string broken = "ALTER CURRENT GRAPH TYPE DROP {(:A => :B)}";
        string[] statements =
        [
            "MATCH (a:A)-[r:R {k:2}]->(b:B) SET a:C REMOVE a:A",
            "MATCH (n:N {k:4}) SET n += {p:'new'}",
            "INSERT (:A), (:B)-[:R]->(:C)",
            "MATCH (a)-[r:T]->(b) DETACH DELETE a DELETE b",
            "MATCH (n:A|B&C|D) WHERE n.x = 1 AND n.y = 2 AND n.z = 3 RETURN n",
            "MATCH (a) RETURN [a.v,NULL] AS k, count(*) AS n GROUP BY [a.v,NULL] ORDER BY k",
            "RETURN EXISTS { MATCH (n) }",
            "RETURN CASE WHEN true THEN coalesce(1, 2) ELSE size([3]) END, {x: 1}, myFunction(1)",
            "MERGE (n) ON CREATE SET n.x = 1 ON MATCH SET n.x = 2",
            "LET x = 1 CALL (x) { RETURN x AS y } RETURN y",
            "ALTER CURRENT GRAPH TYPE SET {(a:A => :I & J {q :: INT}), (b:B =>), (a)-[:R => {p :: STRING}]->(b)}",
            "CREATE FULLTEXT INDEX ix FOR (n:A|B) ON EACH [n.title,n.body]",
            broken,
        ];
        var missing = typeof(GqlQueryStatement).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            .Where(property => property.PropertyType != typeof(string) &&
                typeof(IEnumerable).IsAssignableFrom(property.PropertyType))
            .Select(Name).ToHashSet(StringComparer.Ordinal);
        int total = missing.Count;

        // Act
        foreach (string source in statements)
        {
            var lexer = new TokenLexer(source, GqlLanguageProfile.Instance.ToLexerOptions());
            while (lexer.MoveNext())
            {
                var token = lexer.Current;
                string text = source[..(token.Position + token.Value.Length)];
                var statement = parser.Parse(text);
                if (text == source && source != broken) { statement.Diagnostics.ShouldBeEmpty(text); }
                Visit(statement, text, missing, new HashSet<object>(ReferenceEqualityComparer.Instance));
            }
        }

        // Assert
        _output.WriteLine($"{total} public collection properties");
        missing.ShouldBeEmpty("No nonempty example for " + string.Join(", ", missing));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Hand-built stages keep source order and DETACH across missing lists (#2269)")]
    public void Construct_NullStageAndLists_ShouldKeepOtherItemsInOrder()
    {
        // Arrange
        var a = new GqlPathPattern([], []) { Variable = "a" };
        var b = new GqlPathPattern([], []) { Variable = "b" };
        GqlStage[] stages =
        [
            new GqlInsertStage([a]), null!, new GqlInsertStage(null!), new GqlInsertStage([b]),
            new GqlDeleteStage(["a"]), new GqlDeleteStage(null!, Detach: true), new GqlDeleteStage(["b"]),
        ];

        // Act
        var query = new GqlQueryExpression(stages);

        // Assert
        query.MatchClauses.ShouldBeEmpty();
        query.Creates.ShouldBe(new[] { a, b });
        query.DeleteVariables.ShouldBe(new[] { "a", "b" });
        query.DetachDelete.ShouldBeTrue();
    }

    private static string Name(PropertyInfo property) => $"{property.DeclaringType!.Name}.{property.Name}";

    [RequiresUnreferencedCode(reflectionReason)]
    private static void Visit(object? value, string text, HashSet<string> missing, HashSet<object> seen)
    {
        if (value is null or string || !seen.Add(value)) { return; }
        var type = value.GetType();
        if (type.Assembly != typeof(GqlQueryStatement).Assembly &&
            !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))) { return; }

        foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            var child = property.GetValue(value);
            if (child is IEnumerable collection and not string)
            {
                var items = collection.Cast<object?>().ToArray();
                if (items.Length != 0) { missing.Remove(Name(property)); }
                CheckEdits(collection, items, $"{Name(property)} in {text}");
                foreach (var item in items) { Visit(item, text, missing, seen); }
            }
            else { Visit(child, text, missing, seen); }
        }
    }

    [RequiresUnreferencedCode(reflectionReason)]
    private static void CheckEdits(IEnumerable collection, object?[] items, string context)
    {
        object? item = items.FirstOrDefault();
        if (collection is IList list)
        {
            if (items.Length > 0) { Should.Throw<NotSupportedException>(() => list[0] = item, context); }
            Should.Throw<NotSupportedException>(() => list.Add(item), context);
            Should.Throw<NotSupportedException>(() => list.Remove(item), context);
        }

        // Invoke each implemented interface, including explicit implementations. An array can
        // report IsReadOnly through ICollection<T> and still allow an indexed replacement.
        foreach (var contract in collection.GetType().GetInterfaces())
        {
            if (!contract.IsGenericType) { continue; }
            var definition = contract.GetGenericTypeDefinition();
            if (definition == typeof(IList<>))
            {
                if (items.Length > 0)
                {
                    Reject("set_Item", 0, item);
                    Reject("RemoveAt", 0);
                }
                Reject("Insert", 0, item);
            }
            else if (definition == typeof(ICollection<>))
            {
                Reject("Add", item);
                Reject("Remove", item);
            }
            else if (definition == typeof(IDictionary<,>))
            {
                object? key = item?.GetType().GetProperty("Key")!.GetValue(item);
                object? value = item?.GetType().GetProperty("Value")!.GetValue(item);
                Reject("set_Item", key, value);
                Reject("Add", key, value);
                Reject("Remove", key);
            }

            void Reject(string method, params object?[] arguments)
            {
                var operation = contract.GetMethod(method)!;
                Should.Throw<NotSupportedException>(() =>
                    operation.Invoke(collection, BindingFlags.DoNotWrapExceptions, null, arguments, null),
                    $"{context} via {contract.Name}.{method}");
            }
        }
    }

#if !DEBUG
    // Seventeen edges cross a growth boundary for both lists if the parser builds them incrementally.
    private const string fourEdges = "-[:R]->()-[:R]->()-[:R]->()-[:R]->()";
    private const string sixteenNames = "a,a,a,a,a,a,a,a,a,a,a,a,a,a,a,a";
    private const string sixtyFourNames = sixteenNames + "," + sixteenNames + "," + sixteenNames + "," + sixteenNames;

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Building read-only syntax lists stays within the parse allocation (#2269)")]
    [InlineData("MATCH (a)" + fourEdges + fourEdges + fourEdges + fourEdges + "-[:R]->() RETURN a", 22_640L)]
    [InlineData("INSERT (:A), (:B)-[:R]->(:C)", 5_776L)]
    [InlineData("MATCH (a) DETACH DELETE " + sixtyFourNames + " DELETE a", 16_504L)]
    [InlineData("MATCH (n:P) SET n.k = 1 REMOVE n.old RETURN n", 5_184L)]
    public void Parse_StatementWithLists_ShouldStayWithinAllocation(string text, long ceiling)
    {
        // Arrange
        var parser = new GqlQueryParser();
        parser.Parse(text).Diagnostics.ShouldBeEmpty(text);
        for (int i = 0; i < 100; i++) { GC.KeepAlive(parser.Parse(text)); }
        long minimum = long.MaxValue;

        // Act
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) { GC.KeepAlive(parser.Parse(text)); }
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Assert
        _output.WriteLine($"{minimum / 100} bytes for {text}");
        minimum.ShouldBeLessThanOrEqualTo(100 * ceiling, text);
    }
#endif
}

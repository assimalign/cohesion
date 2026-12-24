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

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

/// <summary>
/// Checks the collections exposed by parsed OQL statements and their allocation cost.
/// </summary>
[Collection("OqlWindowCompatibility")]
public sealed class OqlSyntaxListTests
{
    private const string reflectionReason = "The walk needs all syntax properties and collection interfaces in the untrimmed test host.";
    private readonly ITestOutputHelper _output;

    public OqlSyntaxListTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Every collection of a parsed statement rejects edits, including incomplete input (#2269)")]
    [RequiresUnreferencedCode(reflectionReason)]
    public void Parse_TreesAndPrefixes_ShouldExposeOnlyReadOnlyCollections()
    {
        // Arrange
        var parser = new OqlQueryParser();
        string[] statements =
        [
            "SELECT d.* FROM a AS a UNNEST a.keys AS k JOIN docs AS d ON META(d).id = k LEFT UNNEST d.tags AS t",
            "SELECT META(d).id, UPPER(d.name) FROM items d",
            "SELECT category AS key, COUNT(*) AS n FROM items GROUP BY category AS key ORDER BY key",
            "SELECT CASE WHEN a IN (1,2) THEN [1,2] ELSE {'v':3} END AS v FROM c",
            "SELECT ROW_NUMBER() OVER w AS rn FROM c WINDOW w AS (PARTITION BY a ORDER BY b)",
            "INSERT INTO c (KEY,VALUE) VALUES ('k',1)",
            "UPSERT INTO items (KEY,VALUE) VALUES ('a',1)",
            "UPDATE c SET a=1 UNSET b RETURNING a",
            "MERGE INTO c t USING d s ON KEY s.k WHEN MATCHED THEN UPDATE SET t.a = s.a UNSET t.b " +
                "WHERE s.ok WHEN MATCHED THEN DELETE WHERE t.gone WHEN NOT MATCHED THEN INSERT s " +
                "WHERE s.ok RETURNING t.a AS a",
            "CREATE INDEX ix ON c (a,b)",
        ];
        var missing = typeof(OqlQueryStatement).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            .Where(property => property.PropertyType != typeof(string) &&
                typeof(IEnumerable).IsAssignableFrom(property.PropertyType))
            .Select(Name).ToHashSet(StringComparer.Ordinal);
        int total = missing.Count;

        // Act
        foreach (string source in statements)
        {
            var lexer = new TokenLexer(source, OqlLanguageProfile.Instance.ToLexerOptions());
            while (lexer.MoveNext())
            {
                var token = lexer.Current;
                string text = source[..(token.Position + token.Value.Length)];
                var statement = parser.Parse(text);
                if (text == source) { statement.Diagnostics.ShouldBeEmpty(text); }
                Visit(statement, text, missing, new HashSet<object>(ReferenceEqualityComparer.Instance));
            }
        }

        // Assert
        _output.WriteLine($"{total} public collection properties");
        missing.ShouldBeEmpty("No nonempty example for " + string.Join(", ", missing));
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - SELECT reuses supplied UNNEST and protects one derived from bindings (#2269)")]
    public void Construct_Bindings_ShouldKeepOneReadOnlyUnnestList()
    {
        // Arrange
        var statement = new OqlQueryParser().Parse("SELECT * FROM c UNNEST c.a AS a UNNEST a.b AS b");
        var source = statement.Expression.ShouldBeOfType<OqlSelectExpression>();

        // Act
        var supplied = new OqlSelectExpression("c", null, [], null, [], null, [], false, false,
            unnest: source.Unnest, bindings: source.Bindings);
        var derived = new OqlSelectExpression("c", null, [], null, [], null, [], false, false,
            bindings: source.Bindings);

        // Assert
        supplied.Unnest.ShouldBeSameAs(source.Unnest);
        supplied.Bindings.ShouldBeSameAs(supplied.Unnest);
        derived.Bindings.ShouldBeSameAs(derived.Unnest);
        derived.Unnest.ShouldBe(source.Unnest);
        Should.Throw<NotSupportedException>(() => ((IList)derived.Unnest)[0] = source.Unnest[1]);
    }

    private static string Name(PropertyInfo property) => $"{property.DeclaringType!.Name}.{property.Name}";

    [RequiresUnreferencedCode(reflectionReason)]
    private static void Visit(object? value, string text, HashSet<string> missing, HashSet<object> seen)
    {
        if (value is null or string || !seen.Add(value)) { return; }
        var type = value.GetType();
        if (type.Assembly != typeof(OqlQueryStatement).Assembly &&
            !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))) { return; }

        foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            // A CREATE INDEX prefix can have no first path. Paths itself is always visited.
            if (value is OqlCreateIndexExpression { Paths.Count: 0 } &&
                property.Name == nameof(OqlCreateIndexExpression.Path)) { continue; }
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
    [Theory(DisplayName = "Cohesion Test [OQL] - Building read-only syntax lists stays within the parse allocation (#2269)")]
    [InlineData("SELECT * FROM items AS i JOIN docs AS d ON META(d).id = i.k", 3_896L)]
    [InlineData("SELECT d.* FROM a AS a UNNEST a.keys AS k JOIN docs AS d ON META(d).id = k", 4_976L)]
    [InlineData("SELECT t FROM a AS a LEFT NEST docs AS d ON META(d).id = a.k UNNEST a.tags AS t ORDER BY t", 5_872L)]
    [InlineData("SELECT tag FROM c JOIN d ON META(d).id = c.id UNNEST d.tags AS tag", 4_592L)]
    public void Parse_StatementWithLists_ShouldStayWithinAllocation(string text, long ceiling)
    {
        // Arrange
        var parser = new OqlQueryParser();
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

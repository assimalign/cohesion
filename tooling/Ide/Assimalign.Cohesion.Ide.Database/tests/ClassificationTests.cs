using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide.Database.Internal;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks classification without an engine and the vocabulary shipped for first paint.
/// </summary>
public sealed class ClassificationTests
{
    /// <summary>
    /// Exercises each dialect on incomplete, unbound editor input.
    /// </summary>
    /// <param name="language">The query language.</param>
    /// <param name="prefix">An opening keyword.</param>
    /// <param name="function">A function from its profile.</param>
    /// <returns>The classification check.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Classify: Should color unbound text and skip unknown identifiers")]
    [InlineData("sql", "SELECT", "COUNT")]
    [InlineData("oql", "SELECT", "ARRAY_LENGTH")]
    [InlineData("gql", "RETURN", "labels")]
    public async Task Classify_UnboundText_ShouldRespectLexicalBoundariesAsync(string language, string prefix, string function)
    {
        // Arrange
        await using var tool = new DatabaseTool();
        string text = $"{prefix} {function}(mystery), 'a📚''b', @price + $1 * .5e2 -- foo\r\n/* /* ; */\nend";

        // Act
        var tokens = await tool.ClassifyAsync(new(language, text), CancellationToken.None);

        // Assert
        tokens.Select(t => (text.Substring(t.Start, t.Length), t.Kind)).ShouldBe([
            (prefix, LanguageTokenKind.Keyword), (function, LanguageTokenKind.Function),
            ("'a📚''b'", LanguageTokenKind.String), ("@price", LanguageTokenKind.Parameter),
            ("+", LanguageTokenKind.Operator), ("$1", LanguageTokenKind.Parameter),
            ("*", LanguageTokenKind.Operator), (".5e2", LanguageTokenKind.Number),
            ("-- foo", LanguageTokenKind.Comment), ("/* /* ; */\nend", LanguageTokenKind.Comment)]);
    }

    /// <summary>
    /// Variables resolve across comments and forward references, and end at a statement boundary.
    /// </summary>
    /// <param name="language">The query language.</param>
    /// <param name="text">Text declaring and using v.</param>
    /// <returns>The variable check.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Classify: Should scope variables to a statement")]
    [InlineData("sql", "SELECT v.id FROM orders /* source */ v; SELECT v")]
    [InlineData("oql", "SELECT ARRAY v FOR v IN items END FROM orders; SELECT v")]
    [InlineData("gql", "MATCH (v:Person) RETURN v.name; RETURN v")]
    public async Task Classify_Variables_ShouldColorDeclarationsAndUsesAsync(string language, string text)
    {
        // Arrange
        await using var tool = new DatabaseTool();

        // Act
        var tokens = await tool.ClassifyAsync(new(language, text), CancellationToken.None);

        // Assert
        tokens.Where(t => t.Kind == LanguageTokenKind.Variable).Select(t => t.Start)
            .ShouldBe([text.IndexOf('v'), text.IndexOf('v', text.IndexOf('v') + 1)]);
    }

    /// <summary>
    /// The same SQL spelling can name a function or introduce a join.
    /// </summary>
    /// <returns>The classification check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Classify: Should distinguish CAST, aliases and joins")]
    public async Task Classify_SqlSources_ShouldRecognizeContextAsync()
    {
        // Arrange
        await using var tool = new DatabaseTool();
        string text = "SELECT LEFT(CAST(v.name AS TEXT), 4) AS shortName FROM a, dbo.b v LEFT JOIN c ON true";

        // Act
        var tokens = await tool.ClassifyAsync(new("sql", text));

        // Assert
        tokens.Where(t => t.Kind == LanguageTokenKind.Variable).Select(t => text.Substring(t.Start, t.Length))
            .ShouldBe(["v", "shortName", "v"]);
        tokens.Where(t => text.Substring(t.Start, t.Length) == "LEFT").Select(t => t.Kind)
            .ShouldBe([LanguageTokenKind.Function, LanguageTokenKind.Keyword]);
    }

    /// <summary>
    /// Quoted SQL preview targets and projected columns use their cached catalog kinds.
    /// </summary>
    /// <param name="text">The preview or projection statement.</param>
    /// <param name="relation">The catalog relation.</param>
    /// <param name="column">The projected column, when present.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Classify: Should color quoted SQL preview targets and columns")]
    [InlineData("""SELECT * FROM "INFORMATION_SCHEMA"."TABLES" LIMIT 100;""", "TABLES", null)]
    [InlineData("""SELECT * FROM "dbo"."orders" LIMIT 100;""", "orders", null)]
    [InlineData("""SELECT t."TABLE_NAME" FROM "INFORMATION_SCHEMA"."TABLES" t""", "TABLES", "TABLE_NAME")]
    public void Classify_QuotedSqlNames_ShouldKeepCatalogKinds(string text, string relation, string? column)
    {
        // Arrange
        var names = new CatalogNames(["orders"], ["TABLE_NAME"], []) { SystemTypes = SqlCatalogReader.SystemViews };
        (string Text, LanguageTokenKind Kind)[] expected = column is null
            ? [($"\"{relation}\"", LanguageTokenKind.Type)]
            : [($"\"{column}\"", LanguageTokenKind.Property), ($"\"{relation}\"", LanguageTokenKind.Type)];

        // Act
        var tokens = QueryClassifier.Classify(new("sql", text), names);

        // Assert
        tokens.Where(token => token.Kind is LanguageTokenKind.Type or LanguageTokenKind.Property)
            .Select(token => (text.Substring(token.Start, token.Length), token.Kind)).ShouldBe(expected);
    }

    /// <summary>
    /// Checks GQL bindings while keeping CREATE available for schema statements and MERGE actions.
    /// </summary>
    /// <param name="text">The GQL statement.</param>
    /// <param name="binds">Whether the pattern declares n.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Classify: Should recognize GQL pattern bindings")]
    [InlineData("INSERT (n:Person)", true)]
    [InlineData("CREATE (n:Person)", false)]
    [InlineData("CrEaTe /* comment */ (n:Person)", false)]
    [InlineData("CREATE (n)", false)]
    [InlineData("MERGE (n:Person)", true)]
    [InlineData("MERGE (n:Person) ON CREATE SET n.k = 1", true)]
    [InlineData("CREATE INDEX ix FOR (n:Person) ON (n.k)", true)]
    [InlineData("MATCH p = (n:Person) RETURN p", true)]
    [InlineData("MATCH ()-[:KNOWS]->(n) RETURN n", true)]
    public void Classify_GraphPatterns_ShouldRecognizeVariableBindings(string text, bool binds)
    {
        // Arrange
        int start = text.IndexOf("(n", StringComparison.Ordinal) + 1;

        // Act
        var tokens = QueryClassifier.Classify(new("gql", text), null);

        // Assert
        tokens[0].Kind.ShouldBe(LanguageTokenKind.Keyword);
        tokens.Any(token => token.Start == start && token.Kind == LanguageTokenKind.Variable).ShouldBe(binds);
    }

    /// <summary>
    /// Catalog vocabulary is contextual to the GQL SHOW statement.
    /// </summary>
    /// <param name="statement">A SHOW statement published by the Graph System folder.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Classify: Should color the Graph SHOW vocabulary in context")]
    [InlineData("SHOW LABELS")]
    [InlineData("SHOW RELATIONSHIP TYPES")]
    [InlineData("SHOW PROPERTY KEYS")]
    [InlineData("SHOW INDEXES")]
    [InlineData("SHOW CONSTRAINTS")]
    [InlineData("SHOW CURRENT GRAPH TYPE")]
    [InlineData("SHOW OBJECT OWNERSHIP")]
    public void Classify_GraphShow_ShouldColorCatalogKeywordsInContext(string statement)
    {
        // Arrange
        string text = $"/* Catalog */ {statement}; RETURN labels(n), ownership";

        // Act
        var tokens = QueryClassifier.Classify(new("gql", text), null);

        // Assert
        var names = tokens.Where(token => token.Kind != LanguageTokenKind.Comment)
            .Select(token => (Text: text.Substring(token.Start, token.Length), token.Kind)).ToArray();
        names.Where(token => token.Kind == LanguageTokenKind.Keyword).Select(token => token.Text)
            .ShouldBe([.. statement.Split(' '), "RETURN"]);
        names.ShouldContain(("labels", LanguageTokenKind.Function));
        names.ShouldNotContain(token => token.Text == "ownership");
    }

    /// <summary>
    /// Checks both keyword and function patterns against the vocabulary used by the editor.
    /// </summary>
    /// <param name="language">The query language.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Grammar: Should match the language profiles")]
    [InlineData("sql")]
    [InlineData("oql")]
    [InlineData("gql")]
    public void Grammar_Vocabulary_ShouldMatchClassifier(string language)
    {
        // Arrange
        var profile = StatementTokens.ProfileFor(language);
        var path = new DirectoryInfo(AppContext.BaseDirectory);
        while (path.Parent is not null && !Directory.Exists(Path.Combine(path.FullName, "extensions", "VisualStudioCode")))
        {
            path = path.Parent;
        }
        string file = Path.Combine(path.FullName, "extensions", "VisualStudioCode", "syntaxes", language + ".tmLanguage.json");
        using var grammar = JsonDocument.Parse(File.ReadAllText(file));

        // Act
        string Pattern(string scope) => grammar.RootElement.GetProperty("patterns").EnumerateArray()
            .Single(p => p.TryGetProperty("name", out var n) && n.GetString() == $"{scope}.cohesion.{language}")
            .GetProperty("match").GetString()!;
        static string Words(ReadOnlySpan<string> names) => string.Join("|",
            names.ToArray().Select(name => name.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal));

        // Assert
        Pattern("keyword.control").ShouldBe(@"(?i)\b(?:" + Words(StatementTokens.KeywordsFor(profile)) + @")\b");
        Pattern("support.function").ShouldBe(@"(?i)\b(?:" + Words(profile.Functions) + @")\b(?=\s*\()");
    }
}

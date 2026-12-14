using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class QueryLanguageService
{
    internal static IReadOnlyList<LanguageDiagnostic> Analyze(LanguageDocument document,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var parser = QueryRunner.CreateParser(document.Language);
        var result = new List<LanguageDiagnostic>();
        foreach (var statement in ScriptSplitter.Split(document.Language, document.Text, 0, document.Text.Length, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parsed = parser.Parse(statement.Text);
            result.AddRange(QueryRunner.Diagnostics(statement, parsed.Diagnostics)
                .Where(item => item.Severity == ToolMessageSeverity.Error).Distinct());
        }
        return result;
    }

    internal static async ValueTask<LanguageCompletionList> CompleteAsync(LanguageDocument document, int offset,
        DatabaseWorkspace? workspace, CancellationToken cancellationToken = default)
    {
        var words = new StatementTokens(document, offset, cancellationToken);
        if (words.Suppressed)
        {
            return new([]);
        }

        var items = new List<LanguageCompletion>();
        bool incomplete = false;
        bool keywords = true;
        bool keywordsIfEmpty = true;
        switch (document.Language)
        {
            case "sql" when workspace is not null:
                var context = new SqlContext(words, words.Cursor);
                var sql = await workspace.ReadLanguageCatalogAsync("sql", context.Relation, schema: context.Schema,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                incomplete = sql.Incomplete;
                keywords = !context.Qualified && !context.ExpectsRelation;
                CompleteSql(items, words, context, sql);
                break;
            case "oql" when workspace is not null && words.ExpectsCollection(out string? schema):
                keywords = false;
                if (schema is null || DocumentsCatalogReader.IsSystemSchema(schema))
                {
                    var documents = await workspace.ReadLanguageCatalogAsync("oql", null, schema: schema,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    incomplete = documents.Incomplete;
                    IReadOnlyList<string> names = documents.Collections ?? [];
                    if (schema is not null)
                    {
                        names = documents.SystemTypes?.TryGetValue(schema, out var systemCollections) == true ? systemCollections : [];
                    }
                    foreach (string name in names)
                    {
                        items.Add(new(name, LanguageCompletionKind.Relation, "Collection", words.Quote(name)));
                    }
                }
                break;
            case "oql" when workspace is not null:
                var oql = new OqlContext(words);
                keywords = keywordsIfEmpty = !oql.Qualified;
                if (oql.Collection is { } collection)
                {
                    var catalog = await workspace.ReadLanguageCatalogAsync("oql", null, collection,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    incomplete = catalog.Incomplete;
                    if (catalog.Fields is { } fields)
                    {
                        CompleteDocumentFields(items, words, oql, fields);
                    }
                }
                break;
            case "gql" when workspace is not null:
                string pattern = GraphContext.Pattern(words, words.Cursor);
                bool property = words[words.Cursor - 1].Type == TokenType.Dot;
                if (pattern is "(" or "[" || property)
                {
                    keywords = false;
                    var catalog = await workspace.ReadLanguageCatalogAsync("gql", null, cancellationToken: cancellationToken).ConfigureAwait(false);
                    incomplete = catalog.Incomplete;
                    if (catalog.Graph is { } graph)
                    {
                        CompleteGraph(items, words, graph, pattern, property);
                    }
                }
                break;
        }
        if (keywords || incomplete || keywordsIfEmpty && items.Count == 0)
        {
            foreach (string keyword in words.Keywords)
            {
                items.Add(new(keyword, LanguageCompletionKind.Keyword));
            }
        }
        return new(items, incomplete);
    }

    private static void CompleteDocumentFields(List<LanguageCompletion> items, StatementTokens words, OqlContext context,
        DocumentFieldSample fields)
    {
        DocumentFieldMetadata? parent = null;
        foreach (string? segment in context.Path)
        {
            parent = fields.ChildrenOf(parent?.Path).FirstOrDefault(field => field.Name == segment);
            if (parent is null)
            {
                return;
            }
        }

        if (parent is not null && parent.Kinds.Any(kind => kind.Type == "array"))
        {
            return;
        }
        foreach (var field in fields.ChildrenOf(parent?.Path))
        {
            if (field.Name is null || context.Qualified && field.Name.Length == 0)
            {
                continue;
            }
            string label = field.Name.Length == 0 ? field.Label : field.Name;
            string insert = field.Name.Length == 0 ? words.Quote(context.Alias!) + field.Label : words.Quote(field.Name);
            if (!context.Qualified && field.Name == context.Alias)
            {
                insert = words.Quote(field.Name) + "." + insert;
            }
            items.Add(new(label, LanguageCompletionKind.Field, field.DataTypes, insert));
        }
    }

    private static void CompleteGraph(List<LanguageCompletion> items, StatementTokens words, GraphCatalog graph,
        string pattern, bool property)
    {
        if (property)
        {
            foreach (string key in GraphContext.Keys(words, graph))
            {
                items.Add(new(key, LanguageCompletionKind.Field, "Property", words.Quote(key)));
            }
            return;
        }
        foreach (var definition in GraphContext.Definitions(graph, pattern))
        {
            items.Add(new(definition.Name, LanguageCompletionKind.Type,
                pattern == "(" ? "Label" : "Relationship type", words.Quote(definition.Name)));
        }
    }

    private static void CompleteSql(List<LanguageCompletion> items, StatementTokens words, SqlContext context,
        LanguageCatalog catalog)
    {
        if (context.ExpectsRelation)
        {
            if (context.Schema is { } qualifier && catalog.SystemTypes?.TryGetValue(qualifier, out var views) == true)
            {
                foreach (string view in views)
                {
                    items.Add(new(view, LanguageCompletionKind.Relation, "System view", words.Quote(view)));
                }
                return;
            }

            foreach (var schema in catalog.Sql?.Schemas ?? [])
            {
                if (context.Schema is null)
                {
                    items.Add(new(schema.Name, LanguageCompletionKind.Schema, "Schema", words.Quote(schema.Name)));
                }
                else if (!StringComparer.OrdinalIgnoreCase.Equals(schema.Name, context.Schema))
                {
                    continue;
                }

                string prefix = context.Schema is null && !StringComparer.OrdinalIgnoreCase.Equals(schema.Name, "dbo")
                    ? words.Quote(schema.Name) + "." : "";
                foreach (var table in schema.Tables)
                {
                    items.Add(new(table.Name.Name, LanguageCompletionKind.Relation, $"Table in {schema.Name}",
                        prefix + words.Quote(table.Name.Name)));
                }
                foreach (var view in schema.Views)
                {
                    items.Add(new(view.Name.Name, LanguageCompletionKind.Relation, $"View in {schema.Name}",
                        prefix + words.Quote(view.Name.Name)));
                }
            }
            return;
        }

        foreach (var column in catalog.Columns ?? [])
        {
            items.Add(new(column.Name, LanguageCompletionKind.Field,
                DatabaseWorkspace.DescribeColumn(column).Summary, words.Quote(column.Name)));
        }
        if (!context.Qualified)
        {
            foreach (string function in words.Profile.Functions)
            {
                items.Add(new(function, LanguageCompletionKind.Function, "Built-in function"));
            }
            foreach (var function in catalog.Sql?.Functions ?? [])
            {
                items.Add(new(function.Name, LanguageCompletionKind.Function,
                    $"({function.ParameterTypes}) → {function.ReturnType}", words.Quote(function.Name)));
            }
        }
    }

    internal static async ValueTask<LanguageHover?> HoverAsync(LanguageDocument document, int offset,
        DatabaseWorkspace? workspace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (workspace is null || document.Language == "oql")
        {
            return null;
        }
        var words = new StatementTokens(document, offset, cancellationToken);
        var word = words[words.Hover];
        if (words.Suppressed || !word.IsName)
        {
            return null;
        }

        var range = new TextRange(word.Start, word.End);
        if (document.Language == "gql")
        {
            string pattern = GraphContext.Pattern(words, words.Hover);
            if (pattern is "(" or "[")
            {
                var catalog = await workspace.ReadLanguageCatalogAsync("gql", null, cancellationToken: cancellationToken).ConfigureAwait(false);
                var definition = catalog.Graph is { } graph
                    ? GraphContext.Definitions(graph, pattern).FirstOrDefault(item => item.Name == word.Name) : null;
                if (definition is not null)
                {
                    return new(range, Code(definition.Name) + "\n\n" +
                        string.Join("\n", definition.Properties.Select(property => "- " + Code(property.Name))));
                }
            }
            return null;
        }

        var context = new SqlContext(words, words.Hover);
        if (context.Relation is not { } relation)
        {
            return null;
        }
        var sql = await workspace.ReadLanguageCatalogAsync("sql", relation, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (sql is not { Columns: { } columns, Relation: { } resolved })
        {
            return null;
        }
        static string Describe(SqlColumnMetadata column) =>
            Code(column.Name) + " " + Code(DatabaseWorkspace.DescribeColumn(column).Summary);

        if (context.IsTableName)
        {
            string body = string.Join("\n", columns.Take(30).Select(column => "- " + Describe(column)));
            string more = columns.Count > 30 ? $"\n\nand {columns.Count - 30} more" : "";
            return new(range, Code($"{resolved.Schema}.{resolved.Name}") + "\n\n" + body + more);
        }
        var match = columns.FirstOrDefault(column => StringComparer.OrdinalIgnoreCase.Equals(column.Name, word.SqlName));
        return match is null ? null : new(range, Describe(match));
    }

    // Server-provided names must stay inside code spans even when they contain backticks.
    private static string Code(string text)
    {
        string fence = "`";
        while (text.Contains(fence, StringComparison.Ordinal))
        {
            fence += "`";
        }
        return $"{fence} {text} {fence}";
    }
}

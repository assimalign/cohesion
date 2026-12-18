using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class GraphContext
{
    // A colon can identify a pattern even after a path assignment or a schema's FOR.
    // Exclude only a parenthesis directly after CREATE.
    internal static bool OpensPattern(TokenType opener, string? precedingKeyword)
        => opener == TokenType.LeftBracket || opener == TokenType.LeftParen
            && !string.Equals(precedingKeyword, "CREATE", StringComparison.OrdinalIgnoreCase);

    // A property map also uses a colon. Only a pattern opener, optionally followed
    // by a variable, introduces a label or relationship type.
    internal static string Pattern(StatementTokens words, int index)
    {
        if (words[index - 1].Symbol != ":")
        {
            return "";
        }
        int start = index - 2;
        if (words[start].IsName)
        {
            start--;
        }
        return OpensPattern(words[start].Type, words[start - 1].Text) ? words[start].Symbol : "";
    }

    internal static IEnumerable<GraphDefinitionMetadata> Definitions(GraphCatalog graph, string pattern) => pattern switch
    {
        "(" => graph.Labels,
        "[" => graph.RelationshipTypes,
        _ => []
    };

    internal static IEnumerable<string> Keys(StatementTokens words, GraphCatalog graph)
    {
        string variable = words[words.Cursor - 2].Name;
        for (int index = 3; index < words.Count; index++)
        {
            if (words[index - 2].Name == variable && Pattern(words, index) is "(" or "[")
            {
                var definitions = Definitions(graph, words[index - 3].Symbol);
                return definitions.Where(definition => definition.Name == words[index].Name)
                    .SelectMany(definition => definition.Properties).Select(property => property.Name);
            }
        }
        return graph.Labels.Concat(graph.RelationshipTypes).SelectMany(definition => definition.Properties)
            .Select(property => property.Name).Distinct();
    }
}

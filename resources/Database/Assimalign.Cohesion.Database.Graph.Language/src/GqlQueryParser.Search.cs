using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language;

public sealed partial class GqlQueryParser
{
    private GqlFullTextIndex ParseFullTextFields(string variable, List<string> owners)
    {
        Expect("EACH");
        Expect(TokenType.LeftBracket, "'['");
        var keys = new List<string>();
        do
        {
            var reference = Current;
            string receiver = Identifier();
            if (!Failed && receiver != variable) { Error("CG01022", ErrorMessages.SchemaVariableMismatch, reference); }
            Expect(TokenType.Dot, "'.'");
            var key = Current;
            string property = Identifier(allowKeyword: true);
            if (!Failed && keys.Contains(property)) { Error("CG00002", ErrorMessages.FullTextDuplicate, key); }
            keys.Add(property);
        } while (!Failed && Take(TokenType.Comma));
        Expect(TokenType.RightBracket, "']'");
        string? analyzer = null;
        if (!Failed && Take("OPTIONS"))
        {
            Expect(TokenType.LeftBrace, "'{'");
            if (!Take("ANALYZER")) { Unsupported("FULLTEXT INDEX OPTION", Current); }
            if (!Failed)
            {
                Expect(TokenType.Colon, "':'");
                var value = Current;
                Expect(TokenType.String, "an analyzer string");
                if (!Failed) { analyzer = value.Text[1..^1].Replace("''", "'", StringComparison.Ordinal); }
                if (Current.Type == TokenType.Comma) { Unsupported("FULLTEXT INDEX OPTION", Current); }
                else { Expect(TokenType.RightBrace, "'}'"); }
            }
        }
        return new(owners.AsReadOnly(), keys.AsReadOnly(), analyzer);
    }

    private GqlSearchClause? ParseSearch(IReadOnlyList<GqlPathPattern> paths, bool optional)
    {
        var start = Previous;
        if (optional || paths.Count != 1 || paths[0] is not { Variable: null, Selector: null, Mode: null, Predicate: null } path ||
            path.Nodes.Count is < 1 or > 2 || path.Relationships.Count != path.Nodes.Count - 1 ||
            path.Relationships.Count == 1 && path.Relationships[0] is not { Quantifier: null, Predicate: null, Properties.Count: 0 })
        { Unsupported("SEARCH PATTERN", start); return null; }
        foreach (var node in path.Nodes)
        {
            if (node.Predicate is not null || node.Properties.Count != 0)
            { Unsupported("SEARCH PATTERN", start); return null; }
        }
        string variable = Identifier();
        if (!Failed && variable != (path.Nodes.Count == 1 ? path.Nodes[0].Variable : path.Relationships[0].Variable))
        { Unsupported("SEARCH BINDING", start); return null; }
        Expect("IN");
        Expect(TokenType.LeftParen, "'('");
        if (Is("VECTOR")) { Unsupported("VECTOR INDEX SEARCH", Current); return null; }
        Expect("FULLTEXT");
        Expect("INDEX");
        if (Current.Type == TokenType.Parameter) { Unsupported("PARAMETER SEARCH INDEX", Current); return null; }
        string index = Identifier(allowKeyword: true);
        Expect("FOR");
        if (Failed) { return null; }
        var query = ParsePredicate();
        if (!Failed && (Is("WITH") || Is("WHERE") || Is("OFFSET") || Is("SKIP")))
        { Unsupported("FULLTEXT SEARCH " + Current.Text, Current); return null; }
        var limit = !Failed && Take("LIMIT") ? ParsePageValue() : null;
        Expect(TokenType.RightParen, "')'");
        string? score = null;
        if (!Failed && Take("SCORE")) { Expect("AS"); score = Identifier(); }
        if (!Failed && Is("SEARCH")) { Unsupported("MULTIPLE SEARCH", Current); }
        return new(variable, GqlSearchIndexKind.FullText, index, query, limit, score);
    }
}

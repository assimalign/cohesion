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

    private GqlSchemaCommand ParseVectorOptions(GqlSchemaCommand command)
    {
        if (Failed) { return command; }
        if (Is("WITH")) { Unsupported("VECTOR INDEX FILTER PROPERTIES", Current); return command; }
        Expect("OPTIONS");
        Expect(TokenType.LeftBrace, "'{'");
        int? dimension = null;
        string? similarity = null;
        while (!Failed && Current.Type != TokenType.RightBrace)
        {
            if (Take("DIMENSION"))
            {
                Expect(TokenType.Colon, "':'");
                if (dimension.HasValue || Current.Type != TokenType.Integer ||
                    !int.TryParse(Current.Text, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int count) || count is < 1 or > 2000)
                { Error("CG00002", ErrorMessages.VectorOptions, Current); break; }
                dimension = count;
                Advance();
            }
            else if (Take("SIMILARITY"))
            {
                Expect(TokenType.Colon, "':'");
                if (similarity is not null || Current.Type != TokenType.String ||
                    Current.Text[1..^1].ToLowerInvariant() is not ("cosine" or "euclidean"))
                { Error("CG00002", ErrorMessages.VectorOptions, Current); break; }
                similarity = Current.Text[1..^1].ToLowerInvariant();
                Advance();
            }
            else { Unsupported("VECTOR INDEX OPTION", Current); break; }
            if (!Take(TokenType.Comma)) { break; }
            if (Current.Type == TokenType.RightBrace) { Error("CG00002", ErrorMessages.VectorOptions, Current); }
        }
        if (!Failed && dimension is null) { Error("CG00002", ErrorMessages.VectorOptions, Current); }
        Expect(TokenType.RightBrace, "'}'");
        if (!Failed && Is("WITH")) { Unsupported("VECTOR INDEX FILTER PROPERTIES", Current); }
        return command with { Dimension = dimension, Similarity = similarity };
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
        bool vector = Take("VECTOR");
        if (!vector) { Expect("FULLTEXT"); }
        Expect("INDEX");
        if (Current.Type == TokenType.Parameter) { Unsupported("PARAMETER SEARCH INDEX", Current); return null; }
        string index = Identifier(allowKeyword: true);
        Expect("FOR");
        if (Failed) { return null; }
        var query = ParsePredicate();
        var predicate = vector && !Failed && Take("WHERE") ? ParsePredicate() : null;
        if (!Failed && (Is("WITH") || Is("WHERE") || Is("OFFSET") || Is("SKIP")))
        { Unsupported((vector ? "VECTOR SEARCH " : "FULLTEXT SEARCH ") + Current.Text, Current); return null; }
        if (vector) { Expect("LIMIT"); }
        var limit = !Failed && (vector || Take("LIMIT")) ? ParsePageValue() : null;
        Expect(TokenType.RightParen, "')'");
        string? score = null;
        if (!Failed && Take("SCORE")) { Expect("AS"); score = Identifier(); }
        if (!Failed && Is("SEARCH")) { Unsupported("MULTIPLE SEARCH", Current); }
        return new(variable, vector ? GqlSearchIndexKind.Vector : GqlSearchIndexKind.FullText, index, query, limit, score)
        { Predicate = predicate };
    }
}

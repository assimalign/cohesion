using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;

namespace Assimalign.Cohesion.Database.Graph.Language;

public sealed partial class GqlQueryParser
{
    private GqlQueryExpression ParseCatalog()
    {
        var start = Current;
        Expect("SHOW");
        GqlCatalogSurface? surface = null;
        if (Take("LABELS")) { surface = GqlCatalogSurface.Labels; }
        else if (Take("RELATIONSHIP")) { Expect("TYPES"); surface = GqlCatalogSurface.RelationshipTypes; }
        else if (Take("PROPERTY")) { Expect("KEYS"); surface = GqlCatalogSurface.PropertyKeys; }
        else if (Take("INDEXES")) { surface = GqlCatalogSurface.Indexes; }
        else if (Take("CONSTRAINTS")) { surface = GqlCatalogSurface.Constraints; }
        else if (Take("CURRENT"))
        {
            if (!Is("GRAPH") || !IsWordAt(_position + 1, "TYPE")) { Unsupported("SHOW CURRENT", Previous); }
            else
            {
                Expect("GRAPH"); Expect("TYPE"); surface = GqlCatalogSurface.CurrentGraphType;
                if (Is("AS") || Is("YIELD")) { Unsupported("SHOW CURRENT GRAPH TYPE " + Current.Text.ToUpperInvariant(), Current); }
            }
        }
        else if (Take("OBJECT")) { Expect("OWNERSHIP"); surface = GqlCatalogSurface.ObjectOwnership; }
        else { Unsupported("SHOW " + ParseMemory.Preview(Current.Text), Current); }
        return new GqlQueryExpression([], null, [], [], false, [], Span(start, Previous)) { CatalogSurface = surface };
    }

    private void FindCatalogMutation()
    {
        for (int i = 0; i < _tokens.Count; i++)
        {
            var token = _tokens[i];
            if (token.Type is TokenType.String or TokenType.QuotedIdentifier or TokenType.Comment) { continue; }
            string word = token.Text.ToUpperInvariant();
            if (RejectCreatePattern(word, i)) { return; }
            if (word is "INSERT" or "DELETE" or "DETACH" or "SET" or "REMOVE" or "MERGE" or "DROP" or "ALTER" || IsSchemaStartAt(i))
            {
                Error("CG00007", ErrorMessages.GqlQueryParserFindCatalogMutationVoid, token);
                return;
            }
        }
    }
}

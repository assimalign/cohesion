using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

public sealed partial class OqlQueryParser
{
    private OqlCreateCollectionExpression ParseCreateCollection()
    {
        var start = Current;
        Advance(); // CREATE
        Expect("COLLECTION");
        bool ifNotExists = ParseIfExists(negated: true);
        string name = CollectionName();
        return new OqlCreateCollectionExpression(name, ifNotExists, Span(start, Previous));
    }

    private OqlDropCollectionExpression ParseDropCollection()
    {
        var start = Current;
        Advance(); // DROP
        Expect("COLLECTION");
        bool ifExists = ParseIfExists(negated: false);
        string name = CollectionName();
        return new OqlDropCollectionExpression(name, ifExists, Span(start, Previous));
    }

    // Shared by DDL families. IF is positional, leaving an unquoted name "if" usable.
    private bool ParseIfExists(bool negated)
    {
        if (!StartsExistenceModifier(_position)) { return false; }
        Advance(); // IF
        if (negated) { Expect("NOT"); }
        Expect("EXISTS");
        return true;
    }

    private bool StartsExistenceModifier(int position) => position + 1 < _tokens.Count &&
        IsWord(_tokens[position], "IF") &&
        (IsWord(_tokens[position + 1], "NOT") || IsWord(_tokens[position + 1], "EXISTS"));

    private bool IsDdlExistenceToken(int position)
    {
        bool unique = IsIndexStatement("CREATE") && _tokens.Count > 2 && IsWord(_tokens[1], "UNIQUE");
        int start = unique ? 3 : 2;
        return (IsDdlStatement("CREATE", "COLLECTION") || IsDdlStatement("DROP", "COLLECTION") ||
            IsIndexStatement("CREATE") || IsIndexStatement("DROP")) && StartsExistenceModifier(start) &&
            (position == start + 1 || position == start + 2 && IsWord(_tokens[start + 1], "NOT"));
    }

    private (int Start, int End) FindIndexKeyRange()
    {
        if (!IsIndexStatement("CREATE")) { return (-1, -1); }
        int start = -1;
        int depth = 0;
        for (int i = 0; i < _tokens.Count; i++)
        {
            if (_tokens[i].Type == TokenType.LeftParen)
            {
                if (start < 0) { start = i; }
                depth++;
            }
            else if (_tokens[i].Type == TokenType.RightParen && --depth == 0)
            { return (start, i); }
        }
        return (start, _tokens.Count);
    }

    private bool IsVectorIndex(string verb)
    {
        if (!Is(verb)) { return false; }
        int next = _position + 1;
        if (verb == "CREATE" && next < _tokens.Count && IsWord(_tokens[next], "UNIQUE")) { next++; }
        return next + 1 < _tokens.Count && IsWord(_tokens[next], "VECTOR") && IsWord(_tokens[next + 1], "INDEX");
    }

    private OqlCreateIndexExpression ParseCreateIndex()
    {
        var start = Current;
        int end = FindIndexKeyRange().End;
        bool geoSuffix = end >= 0 && end + 2 < _tokens.Count &&
            IsWord(_tokens[end + 1], "USING") && IsWord(_tokens[end + 2], "GEO");
        Advance(); // CREATE
        bool unique = Take("UNIQUE");
        bool vector = Take("VECTOR");
        if (vector && unique) { Error("CD03029", ErrorMessages.VectorDefinition, Previous); }
        Expect("INDEX");
        bool ifNotExists = ParseIfExists(negated: true);
        string indexName = Identifier();
        Expect("ON");
        string collection = CollectionName();
        Expect(TokenType.LeftParen, "'('");
        var paths = new List<OqlExpression>();
        bool includeMissing = false;
        do
        {
            var token = Current;
            // A repeated key or ALL ARRAY would otherwise report a generic
            // key error before parsing the conflicting USING method.
            if (geoSuffix && !vector && (paths.Count == 1 || Is("ALL")))
            { Error("CD03029", ErrorMessages.GeoDefinition, token); break; }
            if (paths.Count == 32) { Error("CD00009", ErrorMessages.OqlQueryParserParseCreateIndexVoid, token); break; }
            if (vector && (Is("ALL") || Is("DISTINCT")))
            { Error("CD03029", ErrorMessages.VectorDefinition, token); break; }
            if (Is("ALL"))
            {
                AddDiagnostic(QueryDiagnostics.UnsupportedClause("ALL array index key", Profile.Language, Span(token, token)));
                break;
            }
            if (Take("DISTINCT"))
            {
                if (!Is("ARRAY")) { Expect("ARRAY"); break; }
                var array = ParsePrimary();
                if (Failed) { break; }
                paths.Add(array);
                continue;
            }
            OqlPathExpression path;
            if (Take(TokenType.LeftBracket))
            {
                var property = Current;
                Expect(TokenType.String, "a quoted root property");
                Expect(TokenType.RightBracket, "']'");
                path = ParsePath(token, [new(Unquote(property.Text), null)], isTarget: true);
            }
            else { path = ParseDocumentPath(); }
            if (Failed) { break; }
            if (paths.OfType<OqlPathExpression>().Any(prior => prior.Segments.SequenceEqual(path.Segments)))
            { Error("CD00002", ErrorMessages.OqlQueryParserParseCreateIndexVoid2, token); break; }
            paths.Add(path);
            if (vector)
            {
                if (!Take("VECTOR") || Current.Type != TokenType.RightParen)
                { Error("CD03029", ErrorMessages.VectorDefinition, Current); }
                break;
            }
            if (Is("VECTOR")) { Error("CD03029", ErrorMessages.VectorDefinition, Current); break; }
            if (Take("INCLUDE"))
            {
                if (paths.Count != 1) { Error("CD00002", ErrorMessages.IncludeMissingLeadingKey, Previous); break; }
                Expect("MISSING");
                includeMissing = true;
            }
        } while (Take(TokenType.Comma));
        if (!Failed) { Expect(TokenType.RightParen, "')'"); }

        if (vector)
        {
            var (dimension, similarity) = ParseVectorOptions();
            return new OqlCreateIndexExpression(indexName, collection, paths, false, ifNotExists, Span(start, Previous))
            { Method = OqlIndexMethod.Vector, VectorDimension = dimension, VectorSimilarity = similarity };
        }

        if (Failed || !Take("USING"))
        {
            return new OqlCreateIndexExpression(indexName, collection, paths, unique, ifNotExists, Span(start, Previous), includeMissing)
            { Method = OqlIndexMethod.BTree };
        }

        var method = Current;
        if (!IsIndexMethod(method)) { Error("CD00002", ErrorMessages.IndexMethod, method); }
        else { Advance(); }
        bool planar = IsWord(method, "PLANAR");
        bool geo = IsWord(method, "GEO");
        string definition = geo ? ErrorMessages.GeoDefinition : planar ? ErrorMessages.PlanarDefinition : ErrorMessages.FullTextDefinition;
        if (!Failed && (unique || includeMissing || paths.Any(path => path is OqlComprehensionExpression) ||
            (planar || geo) && paths.Count != 1 || geo && Is("WITH")))
        { Error("CD03029", definition, method); }

        string? analyzer = null;
        double? min = null, max = null;
        int? bits = null;
        if (!Failed && Take("WITH"))
        {
            ParseIndexOptions();
            if (!Failed && planar && (min ?? -180) >= (max ?? 180)) { InvalidOption(Previous); }
        }
        if (!Failed && Is("WHERE")) { Error("CD03029", definition, Current); }
        return new OqlCreateIndexExpression(indexName, collection, paths, unique, ifNotExists, Span(start, Previous), includeMissing)
        {
            Method = geo ? OqlIndexMethod.Geo : planar ? OqlIndexMethod.Planar : OqlIndexMethod.FullText,
            FullTextAnalyzer = planar || geo ? null : analyzer ?? "simple",
            PlanarMin = planar ? min ?? -180 : null,
            PlanarMax = planar ? max ?? 180 : null,
            PlanarBits = planar ? bits ?? 26 : null
        };

        // WITH has one object grammar for all USING methods. Only the allowed
        // names, value types and defaults depend on the method.
        void ParseIndexOptions()
        {
            if (!Take(TokenType.LeftBrace)) { InvalidOption(Current); return; }
            if (planar && Take(TokenType.RightBrace)) { return; }
            do
            {
                var option = Current;
                if (OptionString() is not string key || !Take(TokenType.Colon)) { InvalidOption(option); return; }
                switch (key)
                {
                    case "analyzer" when !planar && analyzer is null && OptionString() is string name:
                        if (name is not ("simple" or "english"))
                        { Error("CD03030", ErrorMessages.FullTextAnalyzer, Previous); return; }
                        analyzer = name;
                        break;
                    case "min" when planar && min is null:
                    case "max" when planar && max is null:
                        bool negative = Take(TokenType.Minus);
                        if (!negative) { Take(TokenType.Plus); }
                        if (Current.Type is not (TokenType.Integer or TokenType.Float) ||
                            !double.TryParse(Current.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                            !double.IsFinite(value))
                        { InvalidOption(Current); return; }
                        Advance();
                        if (key == "min") { min = negative ? -value : value; }
                        else { max = negative ? -value : value; }
                        break;
                    case "bits" when planar && bits is null && Current.Type == TokenType.Integer &&
                        int.TryParse(Current.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int level) && level is >= 1 and <= 30:
                        bits = level;
                        Advance();
                        break;
                    default:
                        InvalidOption(option);
                        return;
                }
            } while (Take(TokenType.Comma));
            if (!Take(TokenType.RightBrace)) { InvalidOption(Current); }
        }

        void InvalidOption(Lexeme token) => Error("CD02029", planar ? ErrorMessages.PlanarOptions :
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.SearchOption, "analyzer"), token);
    }

    private static bool IsIndexMethod(Lexeme token) => IsWord(token, "FTS") || IsWord(token, "PLANAR") || IsWord(token, "GEO");

    private (int Dimension, string Similarity) ParseVectorOptions()
    {
        int dimension = 0;
        string? similarity = null;
        if (!Failed && !VectorSuffix() && Take("WITH") && Take(TokenType.LeftBrace))
        {
            do
            {
                var option = Current;
                if (OptionString() is not string key || !Take(TokenType.Colon)) { break; }
                switch (key)
                {
                    case "dimension" when dimension == 0 && Current.Type == TokenType.Integer &&
                        int.TryParse(Current.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count is >= 1 and <= 2000:
                        dimension = count;
                        Advance();
                        break;
                    case "similarity" when similarity is null && OptionString() is string metric:
                        similarity = metric.ToUpperInvariant() switch
                        {
                            "L2" or "EUCLIDEAN" => "L2",
                            "L2_SQUARED" or "EUCLIDEAN_SQUARED" => "L2_SQUARED",
                            "DOT" => "DOT",
                            "COSINE" => "COSINE",
                            _ => null
                        };
                        if (similarity is null) { Error("CD02029", ErrorMessages.VectorOptions, Previous); }
                        break;
                    default:
                        Error("CD02029", ErrorMessages.VectorOptions, option);
                        break;
                }
                if (!Failed && dimension != 0 && Take(TokenType.RightBrace))
                {
                    VectorSuffix();
                    return (dimension, similarity ?? "L2_SQUARED");
                }
            } while (!Failed && Take(TokenType.Comma));
        }
        if (!Failed) { Error("CD02029", ErrorMessages.VectorOptions, Current); }
        return default;

        bool VectorSuffix()
        {
            if (!(Is("INCLUDE") || Is("PARTITION") || Is("WHERE") || Is("USING"))) { return false; }
            Error("CD03029", ErrorMessages.VectorDefinition, Current);
            return true;
        }
    }

    private OqlDropIndexExpression ParseDropIndex()
    {
        var start = Current;
        Advance(); // DROP
        Take("VECTOR");
        Expect("INDEX");
        bool ifExists = ParseIfExists(negated: false);
        string indexName = Identifier();
        Expect("ON");
        string collection = CollectionName();

        return new OqlDropIndexExpression(indexName, collection, ifExists, Span(start, Previous));
    }
}

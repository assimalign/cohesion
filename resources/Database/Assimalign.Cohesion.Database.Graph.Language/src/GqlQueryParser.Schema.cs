using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;

namespace Assimalign.Cohesion.Database.Graph.Language;

public sealed partial class GqlQueryParser
{
    private bool IsSchemaStartAt(int index) =>
        IsWordAt(index, "ALTER") && IsWordAt(index + 1, "CURRENT") && IsWordAt(index + 2, "GRAPH") && IsWordAt(index + 3, "TYPE") ||
        (IsWordAt(index, GqlClauses.Create) || IsWordAt(index, "DROP")) &&
        (IsWordAt(index + 1, "INDEX") || IsWordAt(index, GqlClauses.Create) && (IsWordAt(index + 1, "TEXT") || IsWordAt(index + 1, "FULLTEXT") || (IsWordAt(index + 1, "VECTOR") || IsWordAt(index + 1, "POINT")) && IsWordAt(index + 2, "INDEX")) || IsWordAt(index + 1, "CONSTRAINT") ||
         IsWordAt(index + 1, "LABEL") || IsWordAt(index + 1, "RELATIONSHIP") ||
         IsWordAt(index + 1, "UNIQUE") || IsWordAt(index + 1, "CLOSED") ||
         IsWordAt(index + 1, "GRAPH") && IsWordAt(index + 2, "TYPE"));

    private GqlQueryExpression ParseSchema()
    {
        if (Is("ALTER")) { return ParseGraphType(); }
        var start = Current;
        bool drop = Take("DROP");
        GqlIndexMethod? method = null;
        if (!drop)
        {
            Expect("CREATE");
            if (Take("TEXT")) { method = GqlIndexMethod.Text; }
            else if (Take("FULLTEXT")) { method = GqlIndexMethod.FullText; }
            else if (Take("VECTOR")) { method = GqlIndexMethod.Vector; }
            else if (Take("POINT")) { method = GqlIndexMethod.Point; }
        }
        GqlSchemaObjectKind kind;
        if (method is not null) { Expect("INDEX"); kind = GqlSchemaObjectKind.Index; }
        else if (Take("INDEX"))
        {
            kind = GqlSchemaObjectKind.Index;
            method = drop ? null : GqlIndexMethod.Exact;
        }
        else if (Take("CONSTRAINT")) { kind = GqlSchemaObjectKind.Constraint; }
        else if (Take("LABEL")) { kind = GqlSchemaObjectKind.Label; }
        else if (Take("RELATIONSHIP")) { Expect("TYPE"); kind = GqlSchemaObjectKind.RelationshipType; }
        else { Unsupported(Is("UNIQUE") ? "UNIQUE INDEX" : "CLOSED GRAPH TYPE", Current); return EmptyExpression(); }
        string? name = null;
        if (drop || kind is GqlSchemaObjectKind.Label or GqlSchemaObjectKind.RelationshipType || !Is("IF") && !Is("FOR"))
        { name = Identifier(allowKeyword: true); }
        bool conditional = Take("IF");
        if (conditional) { if (!drop) { Expect("NOT"); } Expect("EXISTS"); }
        var command = new GqlSchemaCommand { Drop = drop, Kind = kind, Method = method, Name = name, IfExists = conditional };
        if (!drop && kind is GqlSchemaObjectKind.Index or GqlSchemaObjectKind.Constraint)
        {
            Expect("FOR");
            Expect(TokenType.LeftParen, "'('");
            bool relationship = Take(TokenType.RightParen);
            if (relationship)
            {
                if (!Take(TokenType.LeftArrow)) { Expect(TokenType.Minus, "'-'"); }
                Expect(TokenType.LeftBracket, "'['");
            }
            string variable = Identifier();
            Expect(TokenType.Colon, "':'");
            string definition = Identifier(allowKeyword: true);
            if (method is GqlIndexMethod.Point or GqlIndexMethod.Vector && Current.Type is TokenType.Pipe or TokenType.Colon or TokenType.Ampersand)
            { Unsupported(method == GqlIndexMethod.Point ? "MULTIPLE POINT INDEX OWNERS" : "MULTIPLE VECTOR INDEX OWNERS", Current); return EmptyExpression(); }
            List<string>? owners = null;
            if (method == GqlIndexMethod.FullText)
            {
                owners = [definition];
                while (!Failed && Take(TokenType.Pipe))
                {
                    var owner = Current;
                    string next = Identifier(allowKeyword: true);
                    if (!Failed && owners.Contains(next)) { Error("CG00002", ErrorMessages.FullTextDuplicate, owner); }
                    owners.Add(next);
                }
            }
            if (relationship)
            {
                Expect(TokenType.RightBracket, "']'");
                if (!Take(TokenType.RightArrow)) { Expect(TokenType.Minus, "'-'"); }
                Expect(TokenType.LeftParen, "'('"); Expect(TokenType.RightParen, "')'");
            }
            else { Expect(TokenType.RightParen, "')'"); }
            if (relationship && method is GqlIndexMethod.Exact or GqlIndexMethod.Text)
            { Unsupported("RELATIONSHIP PROPERTY INDEX", start); return EmptyExpression(); }
            Expect(kind == GqlSchemaObjectKind.Index ? "ON" : "REQUIRE");
            if (owners is not null)
            {
                var index = ParseFullTextFields(variable, owners);
                return new GqlQueryExpression(Array.Empty<GqlStage>(), Span(start, Previous))
                { SchemaCommand = command with { Variable = variable, Relationship = relationship, FullText = index } };
            }
            bool parens = Take(TokenType.LeftParen);
            var propertyStart = Current;
            string reference = Identifier();
            Expect(TokenType.Dot, "'.'");
            string property = Identifier(allowKeyword: true);
            if (!Failed && !string.Equals(variable, reference, StringComparison.Ordinal))
            { Error("CG01022", ErrorMessages.SchemaVariableMismatch, propertyStart); }
            if (!Failed && Current.Type == TokenType.Comma)
            { Unsupported(kind == GqlSchemaObjectKind.Index ? "COMPOSITE INDEX" : "COMPOSITE CONSTRAINT", Current); return EmptyExpression(); }
            if (parens) { Expect(TokenType.RightParen, "')'"); }
            else if (method is GqlIndexMethod.Exact or GqlIndexMethod.Text) { Error("CG00002", ErrorMessages.SchemaIndexParentheses, Current); }
            if (method == GqlIndexMethod.Vector) { command = ParseVectorOptions(command); }
            if (method == GqlIndexMethod.Point)
            {
                if (Current.Type == TokenType.Comma) { Unsupported("COMPOSITE INDEX", Current); return EmptyExpression(); }
                command = ParsePointOptions(command);
            }
            GqlSchemaPropertyType? type = null;
            if (kind == GqlSchemaObjectKind.Constraint)
            {
                Expect("IS");
                if (Take("NOT")) { Expect("NULL"); }
                else if (Take(TokenType.ColonColon))
                {
                    type = ParseSchemaPropertyType("CONSTRAINT TYPE");
                    if (!Failed && (Is("LIST") || Current.Type is TokenType.LeftBracket or TokenType.Bang or TokenType.Pipe || Is("NOT")))
                    { Unsupported("CONSTRAINT TYPE", Current); }
                }
                else
                {
                    bool entityQualifier = Is("NODE") || Is("RELATIONSHIP") || Is("REL");
                    string form = Is("UNIQUE") || entityQualifier && IsWordAt(_position + 1, "UNIQUE") ? "UNIQUE CONSTRAINT"
                        : Is("KEY") || entityQualifier && IsWordAt(_position + 1, "KEY") ? "KEY CONSTRAINT" : "CONSTRAINT " + Current.Text;
                    Unsupported(form, Current);
                }
            }
            command = command with { Definition = definition, Relationship = relationship, Variable = variable, Property = property, Type = type };
        }
        return new GqlQueryExpression(Array.Empty<GqlStage>(), Span(start, Previous)) { SchemaCommand = command };
    }

    private GqlSchemaPropertyType? ParseSchemaPropertyType(string construct)
    {
        if (Failed) { return null; }
        var token = Current;
        GqlSchemaPropertyType? type = token.Type is TokenType.Identifier or TokenType.Keyword or TokenType.Function ? token.Text.ToUpperInvariant() switch
        {
            "BOOLEAN" or "BOOL" => GqlSchemaPropertyType.Boolean,
            "INT8" => GqlSchemaPropertyType.Int8,
            "INT16" => GqlSchemaPropertyType.Int16,
            "INT32" => GqlSchemaPropertyType.Int32,
            "INT64" or "INTEGER" or "INT" => GqlSchemaPropertyType.Int64,
            "FLOAT32" => GqlSchemaPropertyType.Float32,
            "FLOAT64" or "FLOAT" => GqlSchemaPropertyType.Float64,
            "DECIMAL" => GqlSchemaPropertyType.Decimal,
            "VECTOR" => GqlSchemaPropertyType.Vector,
            "POINT" => GqlSchemaPropertyType.Point,
            "STRING" => GqlSchemaPropertyType.String,
            _ => null,
        } : null;
        if (type is null)
        {
            if (token.Type == TokenType.QuotedIdentifier && token.Text.Length <= 2)
            { Error("CG00002", ErrorMessages.GqlQueryParserIdentifierVoid, token); }
            else if (token.Type is TokenType.Identifier or TokenType.Keyword or TokenType.Function or TokenType.QuotedIdentifier)
            { Unsupported(construct + " " + ParseMemory.Preview(token.Text), token); }
            else { Error("CG00002", ErrorMessages.GqlQueryParserIdentifierVoid2, token); }
        }
        else { Advance(); }
        return type;
    }
}

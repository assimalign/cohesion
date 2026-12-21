using System;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private string ParseDefinitionName(ref TokenLexer lexer, string subject)
    {
        if (!IsNameToken(ref lexer))
        {
            AddExpectedDiagnostic(ref lexer, subject);
            return "?";
        }
        string name = CurrentIdentifierText(ref lexer);
        Advance(ref lexer);
        return name;
    }

    // SQL function bodies evaluate ordinary expressions. Their declared
    // parameters and return type still go through the declaration checks.
    private bool AllowsSearchExpression => _declarationExpression is DeclarationExpressionKind.None
        or DeclarationExpressionKind.Function or DeclarationExpressionKind.FunctionQuery;

    private string ParseDefinitionType(ref TokenLexer lexer, string subject)
        => ParseDefinitionType(ref lexer, subject, out _);

    private string ParseDefinitionType(ref TokenLexer lexer, string subject, out DatabaseTypeInfo? resolvedType, bool expressionCast = false)
    {
        resolvedType = null;
        if (!IsIdentifierOrKeyword(ref lexer))
        {
            AddExpectedDiagnostic(ref lexer, "a type name");
            return "?";
        }
        int start = lexer.Current.Position;
        int diagnosticsBeforeType = _parseDiagnostics.Count;
        string type = CurrentText(ref lexer);
        Advance(ref lexer);
        type = ParseTypeNameWords(ref lexer, type);
        type = ParseIntervalQualifier(ref lexer, type, out _);
        string arguments = lexer.Current.Type == TokenType.LeftParen
            ? ParseTypeArguments(ref lexer, subject, type) : string.Empty;
        // ISO temporal precision precedes the time-zone suffix. Also recognize the suffix
        // before arguments, so every spelling receives the same modifier diagnostic.
        type = ParseTimeZoneWords(ref lexer, type);
        if ((type.Equals("tsvector", StringComparison.OrdinalIgnoreCase) || type.Equals("tsquery", StringComparison.OrdinalIgnoreCase)) &&
            (!expressionCast || arguments.Length != 0 || IsWord(ref lexer, "ARRAY") || lexer.Current.Type == TokenType.LeftBracket || !AllowsSearchExpression))
        {
            AddTypeModifierDiagnostic(subject, ErrorMessages.TextExpressionOnly, start, _lastTokenEnd, "CS05100");
        }
        string baseName = type;
        type += arguments;
        if (arguments.Length != 0 && SqlTypeModifiers.IsSpatial(baseName))
        {
            // The normalized type text retains the subtype and SRID. A shared
            // DatabaseTypeInfo carries only the family for a spatial value.
            resolvedType = new DatabaseTypeInfo(SqlTypeModifiers.StorageType(baseName)!.Value);
        }
        else if (_parseDiagnostics.Count == diagnosticsBeforeType &&
            SqlTypeModifiers.TrySplit(type, out string name, out int? first, out int? second))
        {
            if (SqlTypeModifiers.GetError(name, first, second, out string code, isDelimited: type.StartsWith('"')) is { } error)
            {
                AddTypeModifierDiagnostic(subject, error, start, _lastTokenEnd, code);
            }
            else if (SqlTypeNames.TryResolve(name, first, null, second, out var builtIn))
            {
                resolvedType = builtIn;
            }
        }
        if (IsWord(ref lexer, "ARRAY") || lexer.Current.Type == TokenType.LeftBracket)
        {
            int arrayStart = lexer.Current.Position;
            if (IsWord(ref lexer, "ARRAY")) { Advance(ref lexer); }
            if (lexer.Current.Type == TokenType.LeftBracket)
            {
                Advance(ref lexer);
                if (lexer.Current.Type == TokenType.Integer) { Advance(ref lexer); }
                Expect(ref lexer, TokenType.RightBracket, _errorArrayTypeClosingExpected);
            }
            if (resolvedType is null || resolvedType.Type is DatabaseType.Geometry or DatabaseType.Geography || lexer.Current.Type == TokenType.LeftBracket || IsWord(ref lexer, "ARRAY"))
            {
                AddTypeModifierDiagnostic(subject, ErrorMessages.SqlQueryParserParseDefinitionTypeVoid, arrayStart, _lastTokenEnd, "CK00001");
                resolvedType = null;
            }
            else
            {
                type += "[]";
                resolvedType = new DatabaseTypeInfo(DatabaseType.Array, elementType: resolvedType);
            }
        }
        return type;
    }

    // Contextual words: no new keyword reservation and no consumption of column constraints.
    private string ParseTypeNameWords(ref TokenLexer lexer, string type)
    {
        if (type.Equals("DOUBLE", StringComparison.OrdinalIgnoreCase) && IsWord(ref lexer, "PRECISION"))
        {
            return AppendTypeWord(ref lexer, type);
        }
        // PostgreSQL src/backend/parser/gram.y:15130-15140 gives every national name opt_varying.
        if (type.Equals("NATIONAL", StringComparison.OrdinalIgnoreCase) &&
            (IsWord(ref lexer, "CHAR") || IsWord(ref lexer, "CHARACTER")))
        {
            type = AppendTypeWord(ref lexer, type);
        }
        if ((type.Equals("CHAR", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("CHARACTER", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("NCHAR", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("NATIONAL CHAR", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("NATIONAL CHARACTER", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("BINARY", StringComparison.OrdinalIgnoreCase)) && IsWord(ref lexer, "VARYING"))
        {
            return AppendTypeWord(ref lexer, type);
        }
        return ParseTimeZoneWords(ref lexer, type);
    }

    private string ParseTimeZoneWords(ref TokenLexer lexer, string type)
    {
        if ((type.Equals("TIME", StringComparison.OrdinalIgnoreCase) || type.Equals("TIMESTAMP", StringComparison.OrdinalIgnoreCase)) &&
            (IsWord(ref lexer, "WITH") || IsWord(ref lexer, "WITHOUT")))
        {
            // The following WITH or WITHOUT can introduce a JSON wrapper.
            var next = lexer;
            if (AdvancePastComments(ref next) && (IsWord(ref next, "WRAPPER") || IsWord(ref next, "ARRAY") ||
                IsWord(ref next, "CONDITIONAL") || IsWord(ref next, "UNCONDITIONAL"))) { return type; }
            type = AppendTypeWord(ref lexer, type);
            if (!IsWord(ref lexer, "TIME")) { AddExpectedDiagnostic(ref lexer, "TIME in the time-zone type name"); return type; }
            type = AppendTypeWord(ref lexer, type);
            if (!IsWord(ref lexer, "ZONE")) { AddExpectedDiagnostic(ref lexer, "ZONE in the time-zone type name"); return type; }
            type = AppendTypeWord(ref lexer, type);
        }
        return type;
    }

    private string AppendTypeWord(ref TokenLexer lexer, string type)
    {
        type += " " + CurrentText(ref lexer);
        Advance(ref lexer);
        return type;
    }

    private static bool TrySkipTimeZoneType(ref TokenLexer lexer)
    {
        if (!IsWord(ref lexer, "TIMESTAMP") && !IsWord(ref lexer, "TIME")) { return false; }
        var lookahead = lexer;
        if (!MoveTypeLookahead(ref lookahead)) { return false; }
        if (lookahead.Current.Type == TokenType.LeftParen)
        {
            // Only locate the suffix here; ParseTypeArguments owns modifier validation.
            int depth = 1;
            do
            {
                if (!MoveTypeLookahead(ref lookahead) || lookahead.Current.Type == TokenType.Semicolon) { return false; }
                if (lookahead.Current.Type == TokenType.LeftParen) { depth++; }
                else if (lookahead.Current.Type == TokenType.RightParen) { depth--; }
            }
            while (depth > 0);
            if (!MoveTypeLookahead(ref lookahead)) { return false; }
        }
        if (!IsWord(ref lookahead, "WITH") || !MoveTypeLookahead(ref lookahead) ||
            !IsWord(ref lookahead, "TIME") || !MoveTypeLookahead(ref lookahead) ||
            !IsWord(ref lookahead, "ZONE")) { return false; }
        lexer = lookahead;
        return true;
    }

    private static bool MoveTypeLookahead(ref TokenLexer lexer)
    {
        while (lexer.MoveNext())
        {
            if (lexer.Current.Type != TokenType.Comment) { return true; }
        }
        return false;
    }

    private string ParseIntervalQualifier(ref TokenLexer lexer, string type, out int? end)
    {
        end = null;
        if (!type.Equals("INTERVAL", StringComparison.OrdinalIgnoreCase) ||
            !SqlTypeModifiers.IsIntervalField(CurrentText(ref lexer)))
        {
            return type;
        }
        string first = CurrentText(ref lexer);
        type += " " + first;
        end = lexer.Current.Position + lexer.Current.Value.Length;
        Advance(ref lexer);
        if (IsWord(ref lexer, "TO"))
        {
            type += " " + CurrentText(ref lexer);
            Advance(ref lexer);
            string last = CurrentText(ref lexer);
            if (!SqlTypeModifiers.IsIntervalField(last))
            {
                AddExpectedDiagnostic(ref lexer, "an interval field after TO");
                return type;
            }
            if (!SqlTypeModifiers.IsIntervalRange(first, last))
            {
                AddSyntaxDiagnostic(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserParseIntervalQualifierVoid, first, last));
            }
            type += " " + last;
            end = lexer.Current.Position + lexer.Current.Value.Length;
            Advance(ref lexer);
        }
        return type;
    }

    private SqlCreateFunctionExpression ParseCreateFunction(ref TokenLexer lexer, int pos, bool orReplace)
    {
        Advance(ref lexer);
        string name = ParseDefinitionName(ref lexer, "a function name");
        var parameters = new SqlSyntaxList<SqlFunctionParameter>.Builder();
        if (Expect(ref lexer, TokenType.LeftParen, _errorFunctionParametersOpeningExpected))
        {
            if (lexer.Current.Type != TokenType.RightParen)
            {
                do
                {
                    if (parameters.Count > 0)
                    {
                        Advance(ref lexer);
                    }
                    // Replacement compares the stored input name, including case for
                    // delimited names. Normalize an unquoted spelling before storage.
                    bool delimited = CurrentText(ref lexer).StartsWith('"');
                    string parameter = ParseDefinitionName(ref lexer, "a parameter name");
                    if (!delimited) { parameter = parameter.ToLowerInvariant(); }
                    parameters.Add(new SqlFunctionParameter(parameter, ParseDefinitionType(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorFunctionParameterSubject, name, parameter))));
                } while (lexer.Current.Type == TokenType.Comma);
            }
            ExpectDdlToken(ref lexer, TokenType.RightParen, "')' after function parameters");
        }
        ExpectKeyword(ref lexer, "RETURNS", "RETURNS and a result type");
        SqlSyntaxList<SqlFunctionParameter>? columns = null;
        bool returnsSet = StartsSetResult(lexer, out bool table);
        if (returnsSet) { Advance(ref lexer); }
        if (table) { columns = ParseResultColumns(ref lexer); }
        string returnType = table ? "TABLE" :
            ParseDefinitionType(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorFunctionReturnTypeSubject, name));
        string volatility = "VOLATILE";
        bool strict = false, sawVolatility = false, sawNullBehavior = false, sawLanguage = false;
        while (!IsAtEnd(ref lexer) && !IsKeyword(ref lexer, "RETURN"))
        {
            if (IsKeyword(ref lexer, "IMMUTABLE") || IsKeyword(ref lexer, "STABLE") || IsKeyword(ref lexer, "VOLATILE"))
            {
                if (sawVolatility)
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseCreateFunctionVoid);
                }
                sawVolatility = true;
                volatility = CurrentText(ref lexer).ToUpperInvariant();
                Advance(ref lexer);
            }
            else if (IsWord(ref lexer, "LANGUAGE"))
            {
                if (sawLanguage)
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.FunctionLanguageRepeated);
                }
                sawLanguage = true;
                ParseFunctionLanguage(ref lexer);
            }
            else if (IsKeyword(ref lexer, "STRICT") || IsKeyword(ref lexer, "CALLED"))
            {
                if (sawNullBehavior)
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseCreateFunctionVoid2);
                }
                sawNullBehavior = true;
                strict = IsKeyword(ref lexer, "STRICT");
                Advance(ref lexer);
                if (!strict)
                {
                    ExpectKeyword(ref lexer, "ON", "ON after CALLED");
                    ExpectKeyword(ref lexer, "NULL", "NULL after CALLED ON");
                    ExpectKeyword(ref lexer, "INPUT", "INPUT after CALLED ON NULL");
                }
            }
            else
            {
                break;
            }
        }
        bool atomic = IsKeyword(ref lexer, "BEGIN");
        if (atomic)
        {
            Advance(ref lexer);
            ExpectWord(ref lexer, "ATOMIC");
        }
        SqlExpression body;
        if (returnsSet)
        {
            int start = lexer.Current.Position;
            if (!atomic || !IsKeyword(ref lexer, "SELECT"))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SetBodyExpected);
                SkipQueryRemainder(ref lexer);
                body = new SqlSubqueryExpression(EmptyWithQuery(), null);
            }
            else
            {
                var query = ParseSubquery(ref lexer);
                if (query is not SqlSelectExpression)
                {
                    AddUnsupportedSurfaceDiagnostic(start, lexer.Current.Position, ErrorMessages.SetBodyExpected);
                }
                body = new SqlSubqueryExpression(query, Location.Create(1, 1, start, lexer.Current.Position));
            }
        }
        else
        {
            ExpectKeyword(ref lexer, "RETURN", "RETURN and one expression (SQL expression bodies only)");
            body = ParseDeclarationExpression(ref lexer, DeclarationExpressionKind.Function);
        }
        if (atomic)
        {
            Expect(ref lexer, TokenType.Semicolon, ErrorMessages.FunctionReturnTerminatorExpected);
            // The semicolon terminates RETURN or SELECT. Only one after END terminates CREATE.
            _sawSemicolon = false;
            ExpectKeyword(ref lexer, "END", "END");
        }
        return new SqlCreateFunctionExpression(name, parameters.Build(), returnType, volatility, strict, body,
            Location.Create(1, 1, pos, _lastTokenEnd), columns) { OrReplace = orReplace, ReturnsSet = returnsSet };
    }

    private static bool StartsSetResult(TokenLexer lexer, out bool table)
    {
        // Preserve scalar domains named table or setof in the existing grammar.
        table = false;
        if (IsKeyword(ref lexer, "TABLE"))
        {
            table = AdvancePastComments(ref lexer) && lexer.Current.Type == TokenType.LeftParen;
            return table;
        }
        return IsWord(ref lexer, "SETOF") && AdvancePastComments(ref lexer) && IsIdentifierOrKeyword(ref lexer) &&
            !IsKeyword(ref lexer, "RETURN") && !IsKeyword(ref lexer, "BEGIN") && !IsWord(ref lexer, "LANGUAGE") &&
            !IsKeyword(ref lexer, "STRICT") && !IsKeyword(ref lexer, "CALLED") && !IsKeyword(ref lexer, "IMMUTABLE") &&
            !IsKeyword(ref lexer, "STABLE") && !IsKeyword(ref lexer, "VOLATILE");
    }

    private void ParseFunctionLanguage(ref TokenLexer lexer)
    {
        int start = lexer.Current.Position;
        Advance(ref lexer);
        if (!IsNameToken(ref lexer) && lexer.Current.Type != TokenType.String ||
            IsKeyword(ref lexer, "RETURN") || IsKeyword(ref lexer, "BEGIN"))
        {
            AddExpectedDiagnostic(ref lexer, "SQL");
            return;
        }
        // PostgreSQL folds unquoted language names. Quoted names and literals are exact.
        if (!IsWord(ref lexer, "SQL") && CurrentText(ref lexer) is not ("\"sql\"" or "'sql'"))
        {
            RequireSkippedConstruct(start, _lastTokenEnd, "LANGUAGE " + CurrentText(ref lexer));
        }
        Advance(ref lexer);
    }

    private SqlDropFunctionExpression ParseDropFunction(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer);
        string name = ParseDefinitionName(ref lexer, "a function name");
        var types = new SqlSyntaxList<string>.Builder();
        if (Expect(ref lexer, TokenType.LeftParen, _errorFunctionSignatureOpeningExpected))
        {
            if (lexer.Current.Type != TokenType.RightParen)
            {
                string subject = string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorFunctionParameterTypeSubject, name);
                do
                {
                    if (types.Count > 0)
                    {
                        Advance(ref lexer);
                    }
                    ChargeListEntry(ref lexer, types.Count);
                    types.Add(ParseDefinitionType(ref lexer, subject));
                } while (lexer.Current.Type == TokenType.Comma);
            }
            ExpectDdlToken(ref lexer, TokenType.RightParen, "')' after the function signature");
        }
        return new SqlDropFunctionExpression(name, types.Build(), Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private SqlCreateEnumExpression ParseCreateType(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer);
        string name = ParseDefinitionName(ref lexer, "a type name");
        ExpectKeyword(ref lexer, "AS", "AS ENUM");
        if (IsWord(ref lexer, "ENUM")) { Advance(ref lexer); }
        else { AddExpectedDiagnostic(ref lexer, "ENUM"); }
        var labels = new SqlSyntaxList<string>.Builder();
        if (Expect(ref lexer, TokenType.LeftParen, "'('") && lexer.Current.Type != TokenType.RightParen)
        {
            while (true)
            {
                labels.Add(ParseEnumLabel(ref lexer));
                if (lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            }
        }
        Expect(ref lexer, TokenType.RightParen, "')'");
        return new SqlCreateEnumExpression(name, labels.Build(), Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private SqlAlterEnumExpression ParseAlterType(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer);
        string name = ParseDefinitionName(ref lexer, "a type name");
        bool rename = IsWord(ref lexer, "RENAME");
        ExpectWord(ref lexer, rename ? "RENAME" : "ADD");
        ExpectWord(ref lexer, "VALUE");
        bool guard = !rename && ParseExistenceGuard(ref lexer, notExists: true);
        string? oldLabel = null;
        if (rename)
        {
            oldLabel = ParseEnumLabel(ref lexer);
            ExpectWord(ref lexer, "TO");
        }
        string label = ParseEnumLabel(ref lexer);
        string? neighbor = null;
        bool after = !rename && IsWord(ref lexer, "AFTER");
        if (after || !rename && IsWord(ref lexer, "BEFORE"))
        {
            Advance(ref lexer);
            neighbor = ParseEnumLabel(ref lexer);
        }
        return new SqlAlterEnumExpression(name, label, oldLabel, guard, neighbor, after, Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private string ParseEnumLabel(ref TokenLexer lexer)
    {
        if (lexer.Current.Type != TokenType.String)
        {
            AddExpectedDiagnostic(ref lexer, "an enum label in single quotes");
            return string.Empty;
        }
        string label = UnquoteStringLiteral(CurrentText(ref lexer));
        Advance(ref lexer);
        return label;
    }

    private SqlDropTypeExpression ParseDropType(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer);
        bool ifExists = ParseExistenceGuard(ref lexer, notExists: false);
        var names = new SqlSyntaxList<string>.Builder();
        while (true)
        {
            names.Add(ParseDefinitionName(ref lexer, "a type name"));
            if (lexer.Current.Type != TokenType.Comma) { break; }
            Advance(ref lexer);
        }
        if (IsWord(ref lexer, "RESTRICT")) { Advance(ref lexer); }
        else if (IsWord(ref lexer, "CASCADE")) { RejectIdentityConstruct(ref lexer, "DROP TYPE CASCADE"); }
        return new SqlDropTypeExpression(names.Build(), ifExists, Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private SqlCreateDomainExpression ParseCreateDomain(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer);
        string name = ParseDefinitionName(ref lexer, "a domain name");
        if (name.ToUpperInvariant() is "SERIAL" or "BIGSERIAL" or "SMALLSERIAL" or "SERIAL2" or "SERIAL4" or "SERIAL8")
        {
            string error = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SerialTypeUnsupported, name.ToUpperInvariant());
            AddTypeModifierDiagnostic(string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorDomainSubject, name), error, pos, _lastTokenEnd, "CK00001");
        }
        ExpectKeyword(ref lexer, "AS", "AS and a base type");
        string type = ParseDefinitionType(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorDomainSubject, name));
        SqlExpression? defaultValue = null, check = null;
        string? constraint = null;
        bool notNull = false;
        if (IsKeyword(ref lexer, "DEFAULT"))
        {
            Advance(ref lexer);
            defaultValue = ParseDeclarationExpression(ref lexer, DeclarationExpressionKind.DomainDefault);
        }
        if (IsKeyword(ref lexer, "NOT"))
        {
            Advance(ref lexer);
            ExpectKeyword(ref lexer, "NULL", "NULL after NOT");
            notNull = true;
        }
        if (IsKeyword(ref lexer, "CONSTRAINT"))
        {
            Advance(ref lexer);
            constraint = ParseDefinitionName(ref lexer, "a constraint name");
        }
        if (constraint is not null || IsKeyword(ref lexer, "CHECK"))
        {
            ExpectKeyword(ref lexer, "CHECK", "CHECK after a domain constraint name");
            if (Expect(ref lexer, TokenType.LeftParen, _errorDomainCheckOpeningExpected))
            {
                check = ParseDeclarationExpression(ref lexer, DeclarationExpressionKind.Check);
                ExpectDdlToken(ref lexer, TokenType.RightParen, "')' after the domain CHECK");
            }
        }
        return new SqlCreateDomainExpression(name, type, defaultValue, notNull, constraint, check,
            Location.Create(1, 1, pos, _lastTokenEnd));
    }

    private SqlDropDomainExpression ParseDropDomain(ref TokenLexer lexer, int pos)
    {
        Advance(ref lexer);
        string name = ParseDefinitionName(ref lexer, "a domain name");
        return new SqlDropDomainExpression(name, Location.Create(1, 1, pos, _lastTokenEnd));
    }
}

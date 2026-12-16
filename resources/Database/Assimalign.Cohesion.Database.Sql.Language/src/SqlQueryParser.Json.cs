using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private SqlExpression ParseJsonFunction(ref TokenLexer lexer, string name, int start)
    {
        var kind = name == "JSON_VALUE" ? SqlJsonFunctionKind.Value : name == "JSON_QUERY" ? SqlJsonFunctionKind.Query : SqlJsonFunctionKind.Exists;
        RequireSchemaClause(ref lexer, kind == SqlJsonFunctionKind.Value ? SqlClauses.JsonValue : kind == SqlJsonFunctionKind.Query ? SqlClauses.JsonQuery : SqlClauses.JsonExists);
        Advance(ref lexer);
        var context = ParseOperand(ref lexer, OperandRule.Expression);
        Expect(ref lexer, TokenType.Comma, ",");
        var path = ParseOperand(ref lexer, OperandRule.Expression);
        var passing = ParseJsonPassing(ref lexer);
        string? returning = null;
        DatabaseTypeInfo? returningType = null;
        if (kind != SqlJsonFunctionKind.Exists && IsWord(ref lexer, "RETURNING"))
        {
            Advance(ref lexer);
            returning = ParseDefinitionType(ref lexer, "RETURNING", out returningType);
        }
        var result = ParseJsonOptions(ref lexer, kind, context, path, passing, returning, returningType, start, column: false);
        return Nest(ref lexer, result);
    }

    private IReadOnlyList<(string Name, SqlExpression Value)> ParseJsonPassing(ref TokenLexer lexer)
    {
        List<(string Name, SqlExpression Value)>? passing = null;
        if (IsWord(ref lexer, "PASSING"))
        {
            Advance(ref lexer);
            passing = new();
            while (true)
            {
                var value = ParseOperand(ref lexer, OperandRule.Expression);
                ExpectWord(ref lexer, "AS");
                if (!IsIdentifierOrKeyword(ref lexer))
                {
                    AddExpectedDiagnostic(ref lexer, "PASSING variable name");
                    break;
                }
                string alias = CurrentIdentifierText(ref lexer);
                if (lexer.Current.Type != TokenType.QuotedIdentifier && alias.AsSpan().ContainsAnyInRange('A', 'Z'))
                {
                    alias = string.Create(alias.Length, alias, static (output, input) =>
                    {
                        for (int index = 0; index < input.Length; index++)
                        {
                            char character = input[index];
                            output[index] = character is >= 'A' and <= 'Z' ? (char)(character + 'a' - 'A') : character;
                        }
                    });
                }
                passing.Add((alias, value));
                Advance(ref lexer);
                if (lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            }
        }
        return passing is null ? [] : passing.AsReadOnly();
    }

    private SqlJsonFunctionExpression ParseJsonOptions(ref TokenLexer lexer, SqlJsonFunctionKind kind,
        SqlExpression context, SqlExpression path, IReadOnlyList<(string Name, SqlExpression Value)> passing,
        string? returning, DatabaseTypeInfo? returningType, int start, bool column)
    {
        var wrapper = SqlJsonWrapper.Without;
        bool omit = false;
        if (kind == SqlJsonFunctionKind.Query)
        {
            if (IsWord(ref lexer, "WITH") || IsWord(ref lexer, "WITHOUT"))
            {
                bool with = IsWord(ref lexer, "WITH");
                Advance(ref lexer);
                wrapper = with ? SqlJsonWrapper.Unconditional : SqlJsonWrapper.Without;
                if (with && (IsWord(ref lexer, "CONDITIONAL") || IsWord(ref lexer, "UNCONDITIONAL")))
                { wrapper = IsWord(ref lexer, "CONDITIONAL") ? SqlJsonWrapper.Conditional : SqlJsonWrapper.Unconditional; Advance(ref lexer); }
                if (IsWord(ref lexer, "ARRAY")) { Advance(ref lexer); }
                ExpectWord(ref lexer, "WRAPPER");
            }
            if (IsWord(ref lexer, "KEEP") || IsWord(ref lexer, "OMIT"))
            {
                omit = IsWord(ref lexer, "OMIT"); Advance(ref lexer); ExpectWord(ref lexer, "QUOTES");
                if (IsWord(ref lexer, "ON"))
                { Advance(ref lexer); ExpectWord(ref lexer, "SCALAR"); ExpectWord(ref lexer, "STRING"); }
            }
        }
        var empty = SqlJsonBehavior.Null;
        var error = kind == SqlJsonFunctionKind.Exists ? SqlJsonBehavior.False : SqlJsonBehavior.Null;
        SqlExpression? emptyDefault = null, errorDefault = null;
        bool seenEmpty = false, seenError = false;
        while (IsJsonBehavior(ref lexer))
        {
            var behavior = ParseJsonBehavior(ref lexer, out var expression);
            ExpectWord(ref lexer, "ON");
            if (IsWord(ref lexer, "EMPTY") && kind != SqlJsonFunctionKind.Exists && !seenEmpty && !seenError)
            { empty = behavior; emptyDefault = expression; seenEmpty = true; Advance(ref lexer); }
            else if (IsWord(ref lexer, "ERROR") && !seenError)
            { error = behavior; errorDefault = expression; seenError = true; Advance(ref lexer); }
            else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.JsonBehaviorInvalid); break; }
            bool valid = kind == SqlJsonFunctionKind.Exists ? behavior is SqlJsonBehavior.True or SqlJsonBehavior.False or SqlJsonBehavior.Unknown or SqlJsonBehavior.Error
                : behavior is SqlJsonBehavior.Null or SqlJsonBehavior.Error or SqlJsonBehavior.Default
                    // A named domain's base type is only available to the binder.
                    || (kind == SqlJsonFunctionKind.Query || column && returningType is null) &&
                        behavior is SqlJsonBehavior.EmptyArray or SqlJsonBehavior.EmptyObject;
            if (!valid) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.JsonBehaviorInvalid); }
        }
        if (omit && wrapper != SqlJsonWrapper.Without) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.JsonBehaviorInvalid); }
        if (!column) { Expect(ref lexer, TokenType.RightParen, ")"); }
        return new SqlJsonFunctionExpression(kind, context, path, passing, returning, returningType,
            wrapper, omit, empty, emptyDefault, error, errorDefault, Location.Create(1, 1, start, _lastTokenEnd));
    }

    private static bool IsJsonBehavior(ref TokenLexer lexer)
        => IsWord(ref lexer, "ERROR") || IsWord(ref lexer, "NULL") || IsWord(ref lexer, "DEFAULT")
            || IsWord(ref lexer, "EMPTY") || IsWord(ref lexer, "TRUE") || IsWord(ref lexer, "FALSE") || IsWord(ref lexer, "UNKNOWN");

    private SqlJsonBehavior ParseJsonBehavior(ref TokenLexer lexer, out SqlExpression? expression)
    {
        expression = null;
        if (IsWord(ref lexer, "DEFAULT"))
        { Advance(ref lexer); expression = ParseOperand(ref lexer, OperandRule.Expression); return SqlJsonBehavior.Default; }
        if (IsWord(ref lexer, "EMPTY"))
        {
            Advance(ref lexer);
            if (IsWord(ref lexer, "OBJECT")) { Advance(ref lexer); return SqlJsonBehavior.EmptyObject; }
            if (IsWord(ref lexer, "ARRAY")) { Advance(ref lexer); }
            return SqlJsonBehavior.EmptyArray;
        }
        var result = IsWord(ref lexer, "ERROR") ? SqlJsonBehavior.Error : IsWord(ref lexer, "TRUE") ? SqlJsonBehavior.True
            : IsWord(ref lexer, "FALSE") ? SqlJsonBehavior.False : IsWord(ref lexer, "UNKNOWN") ? SqlJsonBehavior.Unknown : SqlJsonBehavior.Null;
        Advance(ref lexer);
        return result;
    }
}

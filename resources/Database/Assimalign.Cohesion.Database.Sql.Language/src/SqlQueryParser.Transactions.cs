using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private string ParseSavepointName(ref TokenLexer lexer)
    {
        if (!IsIdentifierOrKeyword(ref lexer)) { AddExpectedDiagnostic(ref lexer, "savepoint name"); return string.Empty; }
        string name = CurrentIdentifierText(ref lexer);
        if (lexer.Current.Type != TokenType.QuotedIdentifier) { name = name.ToLowerInvariant(); }
        if (name.Length == 0) { AddExpectedDiagnostic(ref lexer, "savepoint name"); }
        Advance(ref lexer);
        return name;
    }

    private static bool NextWord(TokenLexer lexer, string word)
        => MoveTypeLookahead(ref lexer) && IsWord(ref lexer, word);

    private SqlTransactionExpression ParseSetConstraints(ref TokenLexer lexer)
    {
        int start = lexer.Current.Position;
        RequireSchemaClause(ref lexer, SqlClauses.SetConstraints);
        Advance(ref lexer); // SET
        Advance(ref lexer); // CONSTRAINTS
        var names = new SqlSyntaxList<(string? SchemaName, string Name)>.Builder();
        if (IsWord(ref lexer, "ALL"))
        {
            Advance(ref lexer);
        }
        else
        {
            do
            {
                if (IsWord(ref lexer, "ALL"))
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.ConstraintAllRequiresSingleTarget);
                }
                string? schema = null;
                string name = ReadSetConstraintName(ref lexer);
                if (lexer.Current.Type == TokenType.Dot)
                {
                    Advance(ref lexer);
                    schema = name;
                    name = ReadSetConstraintName(ref lexer);
                }
                names.Add((schema, name));
                if (lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            }
            while (true);
        }

        bool deferred = IsWord(ref lexer, "DEFERRED");
        if (deferred || IsWord(ref lexer, "IMMEDIATE")) { Advance(ref lexer); }
        else { AddExpectedDiagnostic(ref lexer, "DEFERRED or IMMEDIATE"); }
        return new SqlTransactionExpression(Location.Create(1, 1, start, _lastTokenEnd), names.Build(), deferred);
    }

    private string ReadSetConstraintName(ref TokenLexer lexer)
    {
        if (lexer.Current.Type == TokenType.QuotedIdentifier && lexer.Current.Value.Length == 2)
        {
            AddExpectedDiagnostic(ref lexer, "a nonempty constraint or schema name");
        }
        return ReadDdlIdentifier(ref lexer);
    }

    private void ParseTransactionModes(ref TokenLexer lexer, ref SqlSyntaxList<SqlTransactionIsolationLevel>.Builder levels, bool required)
    {
        while (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
        {
            int start = lexer.Current.Position;
            if (IsWord(ref lexer, "ISOLATION"))
            {
                required = true;
                RequireSchemaClause(ref lexer, SqlClauses.IsolationLevel);
                Advance(ref lexer);
                if (!IsWord(ref lexer, "LEVEL")) { break; }
                Advance(ref lexer);
                SqlTransactionIsolationLevel level;
                if (IsWord(ref lexer, "SERIALIZABLE")) { level = SqlTransactionIsolationLevel.Serializable; Advance(ref lexer); }
                else if (IsWord(ref lexer, "REPEATABLE"))
                {
                    Advance(ref lexer);
                    if (!IsWord(ref lexer, "READ")) { break; }
                    level = SqlTransactionIsolationLevel.RepeatableRead;
                    Advance(ref lexer);
                }
                else if (IsWord(ref lexer, "READ"))
                {
                    Advance(ref lexer);
                    if (IsWord(ref lexer, "COMMITTED")) { level = SqlTransactionIsolationLevel.ReadCommitted; }
                    else if (IsWord(ref lexer, "UNCOMMITTED")) { level = SqlTransactionIsolationLevel.ReadUncommitted; }
                    else { break; }
                    Advance(ref lexer);
                }
                else { break; }
                levels.Add(level);
                required = false;
            }
            else if (IsWord(ref lexer, "READ") || IsWord(ref lexer, "NOT") || IsWord(ref lexer, "DEFERRABLE"))
            {
                string form = CurrentText(ref lexer).ToUpperInvariant();
                Advance(ref lexer);
                if (form != "DEFERRABLE" && !IsAtEnd(ref lexer))
                { form += " " + CurrentText(ref lexer).ToUpperInvariant(); Advance(ref lexer); }
                RequireSkippedConstruct(start, _lastTokenEnd, form);
                ConsumeRemaining(ref lexer);
                return;
            }
            else if (levels.Count == 0 && !required) { return; }
            else { required = true; break; }

            if (lexer.Current.Type == TokenType.Comma)
            { Advance(ref lexer); required = true; }
        }
        if (required || !IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
        {
            _parseDiagnostics.Add(new Diagnostic
            {
                Code = "CS00012", Message = ErrorMessages.TransactionIsolationSyntax,
                Severity = DiagnosticSeverity.Error, Location = DiagnosticLocation.Absolute,
                Start = lexer.Current.Position, End = lexer.Current.Position + lexer.Current.Value.Length, Line = 1,
            });
            ConsumeRemaining(ref lexer);
        }
    }
}

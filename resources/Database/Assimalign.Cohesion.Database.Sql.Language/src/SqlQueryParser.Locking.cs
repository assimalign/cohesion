using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private void ParseLockingClause(ref TokenLexer lexer, SqlQueryBodyExpression query, bool topLevel, int end)
    {
        int start = lexer.Current.Position;
        Advance(ref lexer); // FOR
        if (IsWord(ref lexer, "NO") || IsWord(ref lexer, "KEY"))
        {
            RequireSkippedConstruct(start, end, "FOR NO KEY UPDATE / FOR KEY SHARE");
        }
        else if (!topLevel)
        {
            AddSyntaxDiagnostic(start, end, ErrorMessages.NestedSelectLock, "CS01079");
        }
        else if (query is not SqlSelectExpression select)
        {
            AddSyntaxDiagnostic(start, end, ErrorMessages.SetOperationLock, "CS01081");
        }
        else if (select.IsDistinct)
        {
            AddSyntaxDiagnostic(start, end, ErrorMessages.DistinctSelectLock, "CS01082");
        }
        else if (select.GroupBy.Count != 0)
        {
            AddSyntaxDiagnostic(start, end, ErrorMessages.GroupedSelectLock, "CS01083");
        }
        else if (select.Having is not null)
        {
            AddSyntaxDiagnostic(start, end, ErrorMessages.HavingSelectLock, "CS01084");
        }
        else if (select.Locking is not null)
        {
            AddSyntaxDiagnostic(start, end, ErrorMessages.MultipleSelectLocks, "CS01080");
        }
        else
        {
            bool update = IsKeyword(ref lexer, "UPDATE");
            Advance(ref lexer);
            SqlSyntaxList<string> tables = [];
            if (IsWord(ref lexer, "OF"))
            {
                var names = new SqlSyntaxList<string>.Builder();
                do
                {
                    Advance(ref lexer);
                    if (!IsCommonTableNameToken(ref lexer))
                    {
                        AddExpectedDiagnostic(ref lexer, ErrorMessages.LockTargetExpected);
                        return;
                    }
                    names.Add(CurrentIdentifierText(ref lexer));
                    Advance(ref lexer);
                } while (lexer.Current.Type == TokenType.Comma);
                tables = names.Build();
            }

            SqlLockWaitPolicy policy = SqlLockWaitPolicy.Wait;
            if (IsWord(ref lexer, "NOWAIT"))
            {
                policy = SqlLockWaitPolicy.NoWait;
                Advance(ref lexer);
            }
            else if (IsWord(ref lexer, "SKIP"))
            {
                Advance(ref lexer);
                if (!IsWord(ref lexer, "LOCKED"))
                {
                    AddExpectedDiagnostic(ref lexer, ErrorMessages.LockedExpected);
                    return;
                }
                policy = SqlLockWaitPolicy.SkipLocked;
                Advance(ref lexer);
            }

            if (!TryReadSelectLockingStrength(lexer, out int nextEnd))
            {
                select.SetLocking(new SqlLockingClause(update, tables, policy));
                return;
            }
            AddSyntaxDiagnostic(lexer.Current.Position, nextEnd, ErrorMessages.MultipleSelectLocks, "CS01080");
        }
        SkipQueryRemainder(ref lexer);
    }

    // DECLARE has no executable cursor grammar. Only probe a candidate tail
    // after CURSOR ... FOR. Let the query grammar disambiguate a column or
    // table named "for" with the implicit alias "share". Keep all other
    // diagnostics and nesting state of the unsupported declaration intact.
    private bool RejectLockingCursor(TokenLexer lexer)
    {
        bool cursor = false;
        while (AdvancePastComments(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
        {
            cursor |= IsWord(ref lexer, "CURSOR");
            if (!cursor || !IsWord(ref lexer, "FOR")) { continue; }
            if (!AdvancePastComments(ref lexer) || !StartsQuery(lexer, queryExpected: true)) { return false; }
            var query = lexer;
            while (AdvancePastComments(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
            {
                if (!TryReadSelectLockingStrength(lexer, out _)) { continue; }
                var probe = new SqlQueryParser(new SqlQueryParserOptions { ExpressionNestingLimit = _nestingLimit })
                {
                    _sourceText = _sourceText,
                    _remainingMemory = _remainingMemory,
                };
                if (IsKeyword(ref query, "WITH")) { probe.ParseWith(ref query); }
                else { probe.ParseQueryExpression(ref query); }
                foreach (var diagnostic in probe._parseDiagnostics)
                {
                    if (diagnostic.Code == "CS01079" || diagnostic.Code == "CK00001" && diagnostic.Start == lexer.Current.Position)
                    {
                        _parseDiagnostics.Add(diagnostic);
                        return true;
                    }
                }
                return false;
            }
            return false;
        }
        return false;
    }
}

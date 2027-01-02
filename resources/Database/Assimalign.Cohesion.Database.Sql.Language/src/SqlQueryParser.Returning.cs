using System;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private SqlSyntaxList<SqlSelectColumn>? ParseReturning(ref TokenLexer lexer, SqlTableReference table, bool onConflict = false,
        SqlSyntaxList<SqlFromItem>? sources = null)
    {
        if (RejectDmlOutput(ref lexer) || !IsKeyword(ref lexer, "RETURNING")) { return null; }
        Advance(ref lexer);
        if (IsWord(ref lexer, "WITH"))
        {
            RequireSkippedConstruct(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length, "RETURNING WITH (...)");
            SkipQueryRemainder(ref lexer);
            return [];
        }

        bool MasksPseudoRelation(string name)
        {
            if (name.Equals(table.Alias ?? table.TableName, StringComparison.OrdinalIgnoreCase)) { return true; }
            for (int i = 0; i < (sources?.Count ?? 0); i++) { if (MasksItem(sources![i], name)) { return true; } }
            return false;
        }

        static bool MasksItem(SqlFromItem item, string name)
        {
            if (MasksReference(item.Table, name)) { return true; }
            for (int i = 0; i < item.Joins.Count; i++) { if (MasksReference(item.Joins[i].Table, name)) { return true; } }
            return false;
        }

        static bool MasksReference(SqlRelationReference reference, string name)
        {
            // A group alias hides its children. An aliasless group exposes their namespaces.
            if (reference is not SqlJoinedTableReference group) { return HasName(reference, name); }
            foreach (var member in group.Members())
            {
                if (HasName(member.Table, name)) { return true; }
            }
            return false;
        }

        static bool HasName(SqlRelationReference reference, string name) =>
            name.Equals(reference.Alias ?? (reference as SqlTableReference)?.TableName,
                StringComparison.OrdinalIgnoreCase);

        // OLD/NEW are contextual pseudo-relations only when a visible relation does not mask them
        // (PostgreSQL src/backend/parser/analyze.c:2773-2786). Keep quoted identifiers ordinary.
        var scan = lexer;
        if (IsAtEnd(ref lexer)) { AddExpectedDiagnostic(ref lexer, "a RETURNING expression"); return []; }
        var columns = ParseSelectColumns(ref lexer, qualifiedStar: false);
        if (_targetListDiagnostic >= 0) { return columns; }
        bool afterDot = false;
        while (!IsAtEnd(ref scan) && scan.Current.Type != TokenType.Semicolon)
        {
            if (scan.Current.Type == TokenType.Comment)
            {
                if (!scan.MoveNext()) { break; }
                continue;
            }
            if (!afterDot && (IsWord(ref scan, "OLD") || IsWord(ref scan, "NEW")) &&
                !MasksPseudoRelation(CurrentText(ref scan)) &&
                IsReturningPseudoRelation(scan))
            {
                RequireSkippedConstruct(scan.Current.Position, scan.Current.Position + scan.Current.Value.Length,
                    $"RETURNING {CurrentText(ref scan).ToUpperInvariant()}.");
            }
            if (onConflict && !afterDot && IsWord(ref scan, "EXCLUDED") &&
                !MasksPseudoRelation(CurrentText(ref scan)) &&
                IsReturningPseudoRelation(scan))
            {
                RequireSkippedConstruct(scan.Current.Position, scan.Current.Position + scan.Current.Value.Length, "EXCLUDED in RETURNING");
            }
            afterDot = scan.Current.Type == TokenType.Dot;
            if (!scan.MoveNext()) { break; }
        }

        if (IsWord(ref lexer, "INTO"))
        {
            RequireSkippedConstruct(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length, "RETURNING ... INTO");
            SkipQueryRemainder(ref lexer);
        }
        return columns;
    }

    private static bool IsReturningPseudoRelation(TokenLexer lexer)
    {
        // A three-part schema.table.column name does not name an OLD/NEW pseudo-relation.
        while (lexer.MoveNext() && lexer.Current.Type == TokenType.Comment) { }
        if (lexer.Current.Type != TokenType.Dot) { return false; }
        while (lexer.MoveNext() && lexer.Current.Type == TokenType.Comment) { }
        return !TryPeekToken(lexer, out string next, out _) || next != ".";
    }

    private bool RejectDmlOutput(ref TokenLexer lexer)
    {
        if (!IsWord(ref lexer, "OUTPUT")) { return false; }
        RequireSkippedConstruct(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length, "OUTPUT");
        SkipQueryRemainder(ref lexer);
        return true;
    }
}

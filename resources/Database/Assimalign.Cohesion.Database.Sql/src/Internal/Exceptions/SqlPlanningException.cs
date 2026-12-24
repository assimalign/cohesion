using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A planner rejection with a stable diagnostic and the offending node's source span.</summary>
internal sealed class SqlPlanningException : DatabaseException
{
    /// <summary>The reference that failed local binding; used to distinguish sibling access from an unknown name.</summary>
    internal SqlColumnReferenceExpression? UnresolvedColumn { get; init; }

    /// <summary>
    /// The qualified wildcard whose relation is missing from the local namespace.
    /// </summary>
    internal SqlQualifiedStarExpression? UnresolvedStar { get; init; }

    /// <summary>A matching local qualifier shadows the same qualifier in every enclosing scope.</summary>
    internal bool HasLocalQualifier { get; init; }

    // Only an explicit USING list has a column token in the authored join.
    private int? UsingColumnIndex { get; init; }

    internal SqlPlanningException(string code, string message, Location? location = null, Exception? innerException = null)
        : base(message, [new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
            Location = location is null ? null : DiagnosticLocation.Absolute,
            Start = location?.Start,
            End = location?.End,
            Line = location?.StartLine ?? 1,
        }], innerException)
    {
    }

    private const string explicitMismatchCode = "CS02100";
    private const string indeterminateCode = "CS02101";

    internal static SqlPlanningException CollationMismatch(bool explicitMismatch, Collation first, Collation second, Location? location)
        => new(explicitMismatch ? explicitMismatchCode : indeterminateCode,
            string.Format(CultureInfo.CurrentCulture,
                explicitMismatch ? ErrorMessages.ExplicitCollationMismatch : ErrorMessages.IndeterminateCollation,
                first.Name, second.Name), location);

    internal static bool IsCollationMismatch(Exception failure)
        => failure is SqlPlanningException { Diagnostics: [{ Code: explicitMismatchCode or indeterminateCode }, ..] };

    internal static SqlPlanningException IdentityViolation(string column, string reason)
        => new("CS03025", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.IdentityColumnViolation, column, reason));

    internal SqlPlanningException At(Location? location) => Diagnostics[0].Start is not null || location is null
        ? this : Relocate(location, UsingColumnIndex, Message);

    internal SqlPlanningException AtJoinColumn(Location? clause, int? index, string name)
    {
        if (clause is null) { return this; }
        string message = index is null && Diagnostics[0].Code is SqlExecutionException.DatatypeMismatchCode or "CS05057"
            ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.NaturalJoinColumnNotComparable, name, Message)
            : Message;
        return Relocate(clause, index, message);
    }

    private SqlPlanningException Relocate(Location? location, int? index, string message)
        => new(Diagnostics[0].Code!, message, location, InnerException)
        {
            UnresolvedColumn = UnresolvedColumn,
            UnresolvedStar = UnresolvedStar,
            HasLocalQualifier = HasLocalQualifier,
            UsingColumnIndex = index
        };

    // The right operand can contain joins of its own. Only the last USING belongs
    // to this clause. Recover its spelling and quotes from the text only on failure.
    internal SqlPlanningException LocateUsingColumn(string text)
    {
        if (UsingColumnIndex is not int index || Diagnostics[0] is not { Start: int start, End: int end })
        {
            return this;
        }

        int position = -1, length = 0;
        bool afterUsing = false;
        int ordinal = -1;
        foreach (var token in new TokenLexer(text.AsSpan(start, end - start), SqlLanguageProfile.Instance.ToLexerOptions()))
        {
            if (token.Type is TokenType.Comment or TokenType.Comma) { continue; }
            if (token.Value.Equals("USING", StringComparison.OrdinalIgnoreCase))
            {
                position = ordinal = -1;
                afterUsing = true;
                continue;
            }
            if (afterUsing)
            {
                afterUsing = false;
                if (token.Type == TokenType.LeftParen) { ordinal = 0; }
                continue;
            }
            if (token.Type == TokenType.RightParen) { ordinal = -1; }
            if (ordinal >= 0 && ordinal++ == index)
            {
                position = start + token.Position;
                length = token.Value.Length;
            }
        }
        if (position < 0) { return this; }
        int line = 1 + text.AsSpan(0, position).Count('\n');
        return Relocate(Location.Create(line, line, position, position + length), null, Message);
    }
}

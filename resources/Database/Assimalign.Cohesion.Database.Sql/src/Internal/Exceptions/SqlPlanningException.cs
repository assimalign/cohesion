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
        ? this : new(Diagnostics[0].Code!, Message, location, InnerException)
        { UnresolvedColumn = UnresolvedColumn, UnresolvedStar = UnresolvedStar, HasLocalQualifier = HasLocalQualifier };
}

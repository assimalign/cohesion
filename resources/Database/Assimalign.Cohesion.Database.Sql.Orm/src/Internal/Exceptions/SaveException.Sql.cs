using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Orm;
using Assimalign.Cohesion.Database.Sql.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SaveException
{
    /// <summary>
    /// Reports that a statement did not find its row.
    /// </summary>
    /// <param name="statement">The statement.</param>
    /// <param name="isOutdated">Whether the row is there with another version.</param>
    /// <returns>The exception for the application.</returns>
    public static SaveException CreateMissing(SqlSaveStatement statement, bool isOutdated)
        => new(isOutdated ? OrmErrorCode.Outdated : OrmErrorCode.NotFound,
            string.Format(CultureInfo.CurrentCulture, isOutdated ? ErrorMessages.EntityOutdated : ErrorMessages.EntityNotFound, statement.Row.Subject));

    /// <summary>
    /// Translates what the database or the connection to it reported.
    /// </summary>
    /// <param name="error">The exception of the client.</param>
    /// <param name="statement">The statement that failed, or <see langword="null"/> when it was not one for a row.</param>
    /// <param name="isLast">Whether success would have stored the changes.</param>
    /// <returns>The exception for the application.</returns>
    public static SaveException Create(SqlClientException error, SqlSaveStatement? statement, bool isLast)
    {
        OrmErrorCode code = error.Diagnostics is [{ Code: var name }, ..] ? name switch
        {
            "CS03037" => OrmErrorCode.AlreadyExists,
            // At the end of a save it is not known which side of the foreign key is wrong.
            "CS03039" when statement is not null => statement.Row.Action == SqlRowAction.Delete ? OrmErrorCode.StillReferenced : OrmErrorCode.ReferenceNotFound,
            "CS03024" => OrmErrorCode.ValueMissing,
            // Another transaction wrote the row, a row of a unique key, or waited for this one in turn.
            "CS04005" or "CS04064" or "CS04065" => OrmErrorCode.Conflict,
            // The database went offline in the middle of the commit. With the kind Unavailable it refused the statement.
            "CS04004" when error.Kind != SqlClientErrorKind.Unavailable => OrmErrorCode.OutcomeUnknown,
            _ => OrmErrorCode.Unknown
        } : OrmErrorCode.Unknown;
        if (code == OrmErrorCode.Unknown)
        {
            code = error.Kind == SqlClientErrorKind.Unavailable ? OrmErrorCode.Unavailable
                : error.ConnectionUsable || error.Kind == SqlClientErrorKind.AuthenticationFailure ? OrmErrorCode.Unknown
                : isLast ? OrmErrorCode.OutcomeUnknown : OrmErrorCode.Unavailable;
        }

        string message = code switch
        {
            OrmErrorCode.Conflict => ErrorMessages.SaveConflict,
            OrmErrorCode.Unavailable => ErrorMessages.DatabaseUnavailable,
            OrmErrorCode.OutcomeUnknown => ErrorMessages.SaveOutcomeUnknown,
            _ when statement is null => isLast ? ErrorMessages.CommitRefused : ErrorMessages.DatabaseUnavailable,
            OrmErrorCode.AlreadyExists => ErrorMessages.EntityAlreadyExists,
            OrmErrorCode.StillReferenced => ErrorMessages.EntityStillReferenced,
            OrmErrorCode.ReferenceNotFound => ErrorMessages.ReferenceNotFound,
            OrmErrorCode.ValueMissing => ErrorMessages.ColumnValueMissing,
            _ => ErrorMessages.SaveRefused
        };
        return new SaveException(code, string.Format(CultureInfo.CurrentCulture, message, statement?.Row.Subject), error);
    }
}

using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Reports that a SQL database did not store the changes of a context.
/// </summary>
internal sealed class SqlSaveException : OrmException
{
    public SqlSaveException(OrmErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public static SqlSaveException CreateNotFound(SqlSaveStatement statement)
        => new(OrmErrorCode.NotFound, string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotFound, statement.Row.Subject));

    /// <summary>
    /// Translates what the database or the connection to it reported.
    /// </summary>
    /// <param name="error">The exception of the client.</param>
    /// <param name="statement">The statement that failed, or <see langword="null"/> when it was not one for a row.</param>
    /// <param name="isLast">Whether success would have stored the changes.</param>
    /// <returns>The exception for the application.</returns>
    public static SqlSaveException Create(SqlClientException error, SqlSaveStatement? statement, bool isLast)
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
        return new SqlSaveException(code, string.Format(CultureInfo.CurrentCulture, message, statement?.Row.Subject), error);
    }
}

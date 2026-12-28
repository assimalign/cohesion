using System.Globalization;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Orm.Internal;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SaveException
{
    /// <summary>
    /// Reports that a statement did not find all of its documents.
    /// </summary>
    /// <param name="statement">The statement.</param>
    /// <param name="isOutdated">Whether all documents are there, but one has another version.</param>
    /// <returns>The exception for the application.</returns>
    public static SaveException CreateMissing(DocumentSaveStatement statement, bool isOutdated)
        => new(isOutdated ? OrmErrorCode.Outdated : OrmErrorCode.NotFound,
            string.Format(CultureInfo.CurrentCulture, isOutdated ? ErrorMessages.EntityOutdated : ErrorMessages.EntityNotFound, statement.Map.Accessor.Type.Name));

    /// <summary>
    /// Translates what the database or the connection to it reported.
    /// </summary>
    /// <param name="error">The exception of the client.</param>
    /// <param name="statement">The statement that failed, or <see langword="null"/> when it was not one for documents.</param>
    /// <param name="isLast">Whether success would have stored the changes.</param>
    /// <returns>The exception for the application.</returns>
    public static SaveException Create(DocumentClientException error, DocumentSaveStatement? statement, bool isLast)
    {
        OrmErrorCode code = error.Diagnostics is [{ Code: var name }, ..] ? name switch
        {
            // A document has the key, or the value of a unique index.
            "CD03012" or "CD03020" => OrmErrorCode.AlreadyExists,
            // Another transaction wrote the document.
            "CD04102" => OrmErrorCode.Conflict,
            // The database went offline in the middle of the commit. With the code Unavailable it refused the statement.
            "CD06102" when error.Code != ProtocolErrorCode.Unavailable => OrmErrorCode.OutcomeUnknown,
            _ => OrmErrorCode.Unknown
        } : OrmErrorCode.Unknown;
        if (code == OrmErrorCode.Unknown)
        {
            code = error.Code switch
            {
                ProtocolErrorCode.Unavailable or ProtocolErrorCode.ConnectionFailure => OrmErrorCode.Unavailable,
                // The connection broke while the client waited for the answer.
                ProtocolErrorCode.Internal => isLast ? OrmErrorCode.OutcomeUnknown : OrmErrorCode.Unavailable,
                _ => OrmErrorCode.Unknown
            };
        }

        string message = code switch
        {
            OrmErrorCode.Conflict => ErrorMessages.SaveConflict,
            OrmErrorCode.Unavailable => ErrorMessages.DatabaseUnavailable,
            OrmErrorCode.OutcomeUnknown => ErrorMessages.SaveOutcomeUnknown,
            _ when statement is null => isLast ? ErrorMessages.CommitRefused : ErrorMessages.DatabaseUnavailable,
            OrmErrorCode.AlreadyExists => ErrorMessages.EntityAlreadyExists,
            _ => ErrorMessages.SaveRefused
        };
        return new SaveException(code, string.Format(CultureInfo.CurrentCulture, message, statement?.Map.Accessor.Type.Name), error);
    }
}

using System.Globalization;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Orm.Internal;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SaveException
{
    /// <summary>
    /// Translates what the database or the connection to it reported.
    /// </summary>
    /// <param name="error">The exception of the client.</param>
    /// <param name="statement">The statement that failed, or <see langword="null"/> when it was not one for nodes and edges.</param>
    /// <param name="isLast">Whether success would have stored the changes.</param>
    /// <returns>The exception for the application.</returns>
    public static SaveException Create(GraphClientException error, GraphSaveStatement? statement, bool isLast)
    {
        var (code, map) = error.Diagnostics is [{ Code: var name, Start: var position }, ..] ? name switch
        {
            // One of the checks in the statement failed.
            "CG02013" when position is { } start && statement?.FindFailure(start) is { } failure => failure,
            // Another transaction changed the same, or the two waited for each other.
            "CG04007" or "CG04024" or "CK04015" => (OrmErrorCode.Conflict, null),
            // The database went offline in the middle of the commit. With the code Unavailable it refused the statement.
            "CG06012" when error.Code != ProtocolErrorCode.Unavailable => (OrmErrorCode.OutcomeUnknown, null),
            _ => (OrmErrorCode.Unknown, null)
        } : (OrmErrorCode.Unknown, default(EntityMap));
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
            OrmErrorCode.AlreadyExists => ErrorMessages.EntityAlreadyExists,
            OrmErrorCode.NotFound => ErrorMessages.EntityNotFound,
            OrmErrorCode.Outdated => ErrorMessages.EntityOutdated,
            OrmErrorCode.StillReferenced => ErrorMessages.EntityStillReferenced,
            OrmErrorCode.ReferenceNotFound => ErrorMessages.ReferenceNotFound,
            OrmErrorCode.Conflict => ErrorMessages.SaveConflict,
            OrmErrorCode.Unavailable => ErrorMessages.DatabaseUnavailable,
            OrmErrorCode.OutcomeUnknown => ErrorMessages.SaveOutcomeUnknown,
            _ => ErrorMessages.SaveRefused
        };
        return new SaveException(code, string.Format(CultureInfo.CurrentCulture, message, map?.Accessor.Type.Name), error);
    }
}

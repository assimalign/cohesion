using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SaveException
{
    // The database takes a longer value, but not a longer key.
    private const int maximumKeyLength = 1_024;

    public static SaveException Create(OrmErrorCode code, string message, EntityMap map)
        => new(code, string.Format(CultureInfo.CurrentCulture, message, map.Accessor.Type.Name));

    /// <summary>
    /// Translates what the database or the connection to it reported.
    /// </summary>
    /// <param name="error">The exception of the client.</param>
    /// <param name="writes">The changes.</param>
    /// <param name="requests">What the client sent for them, or an empty list when it did not come to that.</param>
    /// <returns>The exception for the application.</returns>
    public static SaveException Create(KeyValueClientException error, IReadOnlyList<EntryWrite> writes, IReadOnlyList<KeyValueWrite> requests)
    {
        string? name = error.Diagnostics is [{ Code: var diagnostic }, ..] ? diagnostic : null;
        OrmErrorCode code = name switch
        {
            // Another transaction wrote an entry, or both waited for each other.
            "CV04101" or "CK04015" => OrmErrorCode.Conflict,
            // The database went offline in the middle of the commit. With the code Unavailable it refused the request.
            "CV06102" when error.Code != ProtocolErrorCode.Unavailable => OrmErrorCode.OutcomeUnknown,
            _ => error.Code switch
            {
                ProtocolErrorCode.Unavailable or ProtocolErrorCode.ConnectionFailure => OrmErrorCode.Unavailable,
                // The connection broke while the client waited for the answer.
                ProtocolErrorCode.Internal => requests.Count > 0 ? OrmErrorCode.OutcomeUnknown : OrmErrorCode.Unavailable,
                _ => OrmErrorCode.Unknown
            }
        };
        string message = code switch
        {
            OrmErrorCode.Conflict => ErrorMessages.SaveConflict,
            OrmErrorCode.Unavailable => ErrorMessages.DatabaseUnavailable,
            OrmErrorCode.OutcomeUnknown => ErrorMessages.SaveOutcomeUnknown,
            _ when requests.Count == 0 => ErrorMessages.SaveRefused,
            // The answer has the size and the limit, but not the entry. It can only be the one with a long key, or the largest.
            _ when name == "CV06105" => string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntryTooLarge, writes.Zip(requests).MaxBy(write
                => (write.Second.Key.Length > maximumKeyLength, write.Second.Key.Length + write.Second.Value.GetValueOrDefault().Length)).First.Map.Accessor.Type.Name),
            _ when error.Kind == KeyValueClientErrorKind.ProtocolViolation => ErrorMessages.SaveTooLarge,
            _ => ErrorMessages.SaveRefused
        };
        return new SaveException(code, message, error);
    }
}

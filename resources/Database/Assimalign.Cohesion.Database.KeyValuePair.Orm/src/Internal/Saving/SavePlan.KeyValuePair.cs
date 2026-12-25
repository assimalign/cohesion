using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SavePlan
{
    /// <summary>
    /// Gets the entries that the save changes.
    /// </summary>
    public IReadOnlyList<EntryWrite> Writes => field ??= EntryWrite.Create(Changes.Values);

    /// <summary>
    /// Takes over what the database did.
    /// </summary>
    /// <param name="requests">What the client sent for <see cref="Writes"/>.</param>
    /// <param name="results">The answers in the same order.</param>
    /// <exception cref="SaveException">An entry was not the one that this context saw last, so the database wrote nothing.</exception>
    public void Confirm(IReadOnlyList<KeyValueWrite> requests, IReadOnlyList<KeyValueWriteResult> results)
    {
        if (results[0].Applied)
        {
            foreach (var (write, request, result) in Writes.Zip(requests, results))
            {
                write.Written?.Entry.Stored = new KeyValueClientEntry(request.Key, request.Value!.Value, result.ETag!.Value);
            }

            return;
        }

        foreach ((EntryWrite write, KeyValueWriteResult result) in Writes.Zip(results))
        {
            if (write.Current is not { } current)
            {
                if (result.ETag is not null)
                {
                    throw SaveException.Create(OrmErrorCode.AlreadyExists, ErrorMessages.EntityAlreadyExists, write.Map);
                }
            }
            else if (result.ETag is null)
            {
                throw SaveException.Create(OrmErrorCode.NotFound, ErrorMessages.EntityNotFound, write.Map);
            }
            else if (result.ETag != current.Stored?.ETag)
            {
                // Somebody else wrote the entry. The next attempt reads it again and changes only what this save changes.
                current.Stored = null;
            }
        }

        throw new SaveException(OrmErrorCode.Conflict, ErrorMessages.SaveConflict);
    }
}

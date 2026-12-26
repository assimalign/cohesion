using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.KeyValuePair;

/// <summary>
/// Several puts and deletes that apply together. When the condition of one of them does not hold,
/// none of them changes anything. The result is a result set with the columns <c>applied</c>
/// (boolean) and <c>etag</c> (int64) and one row for each write, in the order of the request.
/// </summary>
/// <remarks>
/// <para>
/// <c>applied</c> is the same in every row. When it is true, <c>etag</c> is the new etag of a put
/// and null for a delete. When it is false, <c>etag</c> is the current etag of the key, or null when
/// the key has no visible entry, so the rows tell which conditions did not hold. A conditional
/// miss is a first-class outcome, never an exception.
/// </para>
/// <para>
/// A delete of a key without an entry holds nothing back as long as it has no condition. The
/// affected count is the number of entries that were written or deleted.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("KeyValueWriteRequest Operation={Operation} Writes={Writes.Count}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.KeyValueWriteRequest.DebugView))]
public sealed class KeyValueWriteRequest : KeyValueRequest
{
    /// <summary>
    /// Initializes a new <see cref="KeyValueWriteRequest"/>.
    /// </summary>
    /// <param name="writes">
    /// The writes: <see cref="KeyValuePutRequest"/> and <see cref="KeyValueDeleteRequest"/> instances, at most one for each key.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="writes"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="writes"/> is empty, contains another request than a put or a delete, or has two writes for one key.
    /// </exception>
    public KeyValueWriteRequest(IReadOnlyList<KeyValueRequest> writes)
        : base(KeyValueOperation.Write)
    {
        ArgumentNullException.ThrowIfNull(writes);
        KeyValueRequest[] copy = [.. writes];
        if (copy.Length == 0)
        {
            throw new ArgumentException(ErrorMessages.WritesRequired, nameof(writes));
        }

        HashSet<IndexKey> keys = new(copy.Length);
        foreach (KeyValueRequest write in copy)
        {
            IndexKey key = write switch
            {
                KeyValuePutRequest put => new IndexKey(put.Key),
                KeyValueDeleteRequest delete => new IndexKey(delete.Key),
                _ => throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WriteKindInvalid, write?.GetType().Name ?? "null"), nameof(writes)),
            };

            if (!keys.Add(key))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WriteKeyRepeated, key), nameof(writes));
            }
        }

        Writes = copy;
    }

    /// <summary>
    /// Gets the puts and deletes, in the order of the rows in the result.
    /// </summary>
    public IReadOnlyList<KeyValueRequest> Writes { get; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.KeyValuePair.KeyValueWriteRequest _target;

        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.KeyValueWriteRequest value)
        {
            _target = value;
        }

        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.KeyValuePair.KeyValueRequest> Writes => _target.Writes;
        public global::Assimalign.Cohesion.Database.KeyValuePair.KeyValueOperation Operation => _target.Operation;
    }
}

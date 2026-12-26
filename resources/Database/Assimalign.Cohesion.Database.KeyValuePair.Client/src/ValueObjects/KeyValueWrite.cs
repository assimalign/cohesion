using System;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client;

/// <summary>
/// One put or delete of <see cref="KeyValueConnection.WriteAsync"/>, optionally conditional.
/// </summary>
public readonly struct KeyValueWrite
{
    private KeyValueWrite(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte>? value, KeyValueWriteCondition? condition)
    {
        Key = key;
        Value = value;
        Condition = condition;
    }

    /// <summary>
    /// Gets the key to write or delete.
    /// </summary>
    public ReadOnlyMemory<byte> Key { get; }

    /// <summary>
    /// Gets the value to store, or null for a delete.
    /// </summary>
    public ReadOnlyMemory<byte>? Value { get; }

    /// <summary>
    /// Gets the condition that the key's current entry must meet, or null for an unconditional write.
    /// </summary>
    public KeyValueWriteCondition? Condition { get; }

    /// <summary>
    /// Creates a put, which inserts or replaces the entry of a key.
    /// </summary>
    /// <param name="key">The key to write.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="condition">The write condition, or null for an unconditional put.</param>
    /// <returns>The put.</returns>
    public static KeyValueWrite Put(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, KeyValueWriteCondition? condition = null)
        => new(key, value, condition);

    /// <summary>
    /// Creates a delete of the entry of a key.
    /// </summary>
    /// <param name="key">The key to delete.</param>
    /// <param name="expectedETag">The etag the current entry must carry, or null for an unconditional delete.</param>
    /// <returns>The delete.</returns>
    public static KeyValueWrite Delete(ReadOnlyMemory<byte> key, long? expectedETag = null)
        => new(key, null, expectedETag is { } etag ? KeyValueWriteCondition.IfETagMatches(etag) : null);
}

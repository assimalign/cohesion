namespace Assimalign.Cohesion.Database.KeyValuePair;

/// <summary>
/// Identifies the operation categories of the key-value engine's typed requests.
/// </summary>
public enum KeyValueOperation : byte
{
    /// <summary>Point read of one key's visible entry.</summary>
    Get = 0,

    /// <summary>Insert or replace one key's entry, optionally conditional (compare-and-swap).</summary>
    Put,

    /// <summary>Delete one key's entry, optionally conditional (compare-and-swap).</summary>
    Delete,

    /// <summary>Visibility probe for one key.</summary>
    Exists,

    /// <summary>Ordered range scan over the key space.</summary>
    Scan,

    /// <summary>Read-only discovery of the database's key spaces and catalog metadata.</summary>
    KeySpaces,

    /// <summary>Invokes a registered scalar function or lists the registered signatures.</summary>
    Function,

    /// <summary>Put and delete the entries of several keys together, each optionally conditional.</summary>
    Write,
}

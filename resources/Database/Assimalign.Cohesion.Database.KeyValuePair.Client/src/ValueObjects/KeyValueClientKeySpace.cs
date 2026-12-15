namespace Assimalign.Cohesion.Database.KeyValuePair.Client;

/// <summary>
/// A key space and its primary index in the connected database.
/// </summary>
public readonly struct KeyValueClientKeySpace
{
    internal KeyValueClientKeySpace(string databaseName, long keySpaceId, int entrySpaceFormatVersion,
        string primaryIndexName, string indexKind, bool isUnique)
    {
        DatabaseName = databaseName;
        KeySpaceId = keySpaceId;
        EntrySpaceFormatVersion = entrySpaceFormatVersion;
        PrimaryIndexName = primaryIndexName;
        IndexKind = indexKind;
        IsUnique = isUnique;
    }

    /// <summary>
    /// Gets the database name.
    /// </summary>
    public string DatabaseName { get; }

    /// <summary>
    /// Gets the key-space identifier within the database.
    /// </summary>
    public long KeySpaceId { get; }

    /// <summary>
    /// Gets the entry-space storage format version reported by the server.
    /// </summary>
    public int EntrySpaceFormatVersion { get; }

    /// <summary>
    /// Gets the primary index name.
    /// </summary>
    public string PrimaryIndexName { get; }

    /// <summary>
    /// Gets the primary index kind as reported by the server.
    /// </summary>
    public string IndexKind { get; }

    /// <summary>
    /// Gets whether the primary index is unique.
    /// </summary>
    public bool IsUnique { get; }
}

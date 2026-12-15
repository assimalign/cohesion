namespace Assimalign.Cohesion.Database.KeyValuePair.Client;

/// <summary>
/// Statistics for live entries in the connected database.
/// </summary>
public readonly struct KeyValueClientStatistics
{
    internal KeyValueClientStatistics(long entryCount, long approximateBytes)
    {
        EntryCount = entryCount;
        ApproximateBytes = approximateBytes;
    }

    /// <summary>
    /// Gets the number of live entries.
    /// </summary>
    public long EntryCount { get; }

    /// <summary>
    /// Gets the sum of the live keys' and values' byte lengths before encoding.
    /// Excludes version stamps, obsolete versions, indexes and other storage overhead.
    /// </summary>
    public long ApproximateBytes { get; }
}

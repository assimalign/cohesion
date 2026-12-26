using System;
using System.Collections.Generic;
using System.Threading;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The statements that one open database keeps, so that a repeated text is not read again.
/// </summary>
/// <remarks>
/// <para>
/// The hash of the text selects a bucket. A bucket is one immutable array, so a reader takes no lock. A
/// writer publishes a new array with a single compare-exchange, and a writer that loses gives up: the
/// next execution of its text finds no entry and adds one.
/// </para>
/// <para>
/// Each bucket holds both limits, the number of entries and their weight. The entry whose last use is
/// the oldest leaves first. Time is the number of added entries, so a use writes to an entry only when
/// another one came in since its last use.
/// </para>
/// </remarks>
/// <typeparam name="TEntry">What the model keeps for a statement.</typeparam>
internal sealed class DatabaseStatementCache<TEntry> where TEntry : DatabaseStatementEntry
{
    internal const int TextLimit = 40_960;
    internal const int BucketWeightLimit = 2 * 1024 * 1024;
    internal const int EntryLimit = buckets * ways;
    internal const int WeightLimit = buckets * BucketWeightLimit;
    private const int buckets = 8;
    private const int ways = 16;

    private readonly TEntry[]?[] _buckets = new TEntry[]?[buckets];
    private int _clock;

    internal int Count => Measure().Count;
    internal int Weight => Measure().Weight;

    /// <summary>
    /// Gets the entries that can belong to a text, the newest first. The caller compares the whole key.
    /// </summary>
    internal ReadOnlySpan<TEntry> Read(string text) => Volatile.Read(ref _buckets[Bucket(text)]);

    /// <summary>
    /// Takes the entry of a text, for a model whose key is the text alone.
    /// </summary>
    internal TEntry? Find(string text)
    {
        foreach (var entry in Read(text))
        {
            if (string.Equals(entry.Text, text, StringComparison.Ordinal))
            {
                Use(entry);
                return entry;
            }
        }
        return null;
    }

    /// <summary>
    /// Notes that an execution takes an entry.
    /// </summary>
    internal void Use(TEntry entry)
    {
        int now = Volatile.Read(ref _clock);
        if (entry.LastUse != now) { entry.LastUse = now; }
    }

    /// <summary>
    /// Keeps an entry in place of an older one with the same key.
    /// </summary>
    internal void Add(TEntry entry)
    {
        if (entry.Weight > BucketWeightLimit) { return; }
        int now = entry.LastUse = Interlocked.Increment(ref _clock);
        ref var slot = ref _buckets[Bucket(entry.Text)];
        var previous = Volatile.Read(ref slot);
        var kept = new List<TEntry>(ways + 1) { entry };
        int weight = entry.Weight;
        foreach (var old in previous ?? [])
        {
            if (old.IsFor(entry)) { continue; }
            kept.Add(old);
            weight += old.Weight;
        }
        while (kept.Count > ways || weight > BucketWeightLimit)
        {
            int oldest = 1;
            for (int i = 2; i < kept.Count; i++)
            {
                // The difference stays right when the clock wraps around.
                if (now - kept[i].LastUse >= now - kept[oldest].LastUse) { oldest = i; }
            }
            weight -= kept[oldest].Weight;
            kept.RemoveAt(oldest);
        }
        Interlocked.CompareExchange(ref slot, [.. kept], previous);
    }

    /// <summary>
    /// Copies the entries that the model still accepts, as they are or with a new key for the same text.
    /// </summary>
    internal DatabaseStatementCache<TEntry> Select(Func<TEntry, TEntry?> accept)
    {
        var result = new DatabaseStatementCache<TEntry> { _clock = Volatile.Read(ref _clock) };
        for (int i = 0; i < buckets; i++)
        {
            List<TEntry>? kept = null;
            foreach (var entry in Volatile.Read(ref _buckets[i]) ?? [])
            {
                if (accept(entry) is { } accepted) { (kept ??= []).Add(accepted); }
            }
            result._buckets[i] = kept?.ToArray();
        }
        return result;
    }

    private static int Bucket(string text) => text.GetHashCode(StringComparison.Ordinal) & (buckets - 1);

    private (int Count, int Weight) Measure()
    {
        int count = 0;
        int weight = 0;
        for (int i = 0; i < buckets; i++)
        {
            foreach (var entry in Volatile.Read(ref _buckets[i]) ?? [])
            {
                count++;
                weight += entry.Weight;
            }
        }
        return (count, weight);
    }
}

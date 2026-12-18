using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// An immutable snapshot of transaction identities in a verified journal prefix.
/// </summary>
/// <remarks>
/// The snapshot contains no page data and excludes the storage header's separate checkpoint
/// anchor. It remains valid after the journal changes or closes.
/// </remarks>
public sealed class StorageJournalSummary
{
    // The scan relinquishes both sets. Never retain the page plan or a borrowed payload here.
    internal StorageJournalSummary(HashSet<long> sequences, HashSet<long> committed, long maxSequence)
    {
        Sequences = new ReadOnlySet<long>(sequences);
        CommittedSequences = new ReadOnlySet<long>(committed);
        MaxSequence = maxSequence;
    }

    /// <summary>
    /// Gets the distinct positive sequences in non-checkpoint record headers and in the
    /// active lists of all checkpoint records. A checkpoint's own header contributes no writer.
    /// </summary>
    public IReadOnlySet<long> Sequences { get; }

    /// <summary>
    /// Gets the sequence numbers of all commit records in the prefix.
    /// </summary>
    public IReadOnlySet<long> CommittedSequences { get; }

    /// <summary>
    /// Gets the highest member of <see cref="Sequences"/>, or zero for an empty set.
    /// </summary>
    public long MaxSequence { get; }
}

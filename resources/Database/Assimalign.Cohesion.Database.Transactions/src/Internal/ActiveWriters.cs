namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The writers in flight at one moment, as the snapshots captured from then on see them until a writer
/// begins or ends.
/// </summary>
/// <param name="Sequences">Their sequences in ascending order. The array is shared: nobody writes to it.</param>
/// <param name="Next">A sequence above every writer that had begun by then.</param>
internal sealed record ActiveWriters(ulong[] Sequences, ulong Next);

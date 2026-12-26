using System.Collections.Generic;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphCatalog
{
    // The transactions that changed the catalog, as long as a snapshot may still tell them apart.
    private readonly List<TransactionSequence> _writers = [];
    private long _version;

    /// <summary>
    /// Finds the number of the state that a snapshot sees. Two snapshots with one number see the same catalog.
    /// </summary>
    /// <param name="snapshot">The snapshot that reads the catalog.</param>
    /// <returns>
    /// The number, or null when the snapshot misses a change or belongs to the transaction that makes one.
    /// </returns>
    internal long? FindVersion(TransactionSnapshot snapshot)
    {
        lock (_sync)
        {
            foreach (var writer in _writers)
            {
                if (writer == snapshot.Owner || !snapshot.IsVisible(writer)) { return null; }
            }
            return _version;
        }
    }

    // Runs before the change: from then on, no snapshot without the change gets a number.
    private void NoteChange(TransactionSequence writer)
    {
        var bound = _coordinator.PruneBound;
        lock (_sync)
        {
            _writers.RemoveAll(item => item < bound);
            if (!_writers.Contains(writer)) { _writers.Add(writer); }
            _version++;
        }
    }
}

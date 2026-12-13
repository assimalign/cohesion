using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Registers HNSW graphs with a database's shared maintenance directory.
/// The model persists the exported registrations and owns its DDL and reader horizons.
/// </summary>
[DebuggerDisplay("HnswIndexManager")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class HnswIndexManager
{
    private readonly BTreeIndexManager _manager;
    private readonly Dictionary<(ulong Owner, string Name), HnswIndex> _indexes = new();

    private HnswIndexManager(BTreeIndexManager manager) { _manager = manager; }

    /// <summary>
    /// Checks every supplied graph format before registering any of these structures.
    /// </summary>
    /// <param name="manager">The database manager whose maintenance grant and physical transaction resolver are shared.</param>
    /// <param name="existingIndexes">Live catalog registrations recovered by the model.</param>
    /// <returns>The graph directory.</returns>
    /// <exception cref="ArgumentNullException">The manager is null.</exception>
    /// <exception cref="IndexFormatException">A registered structure has an unsupported format.</exception>
    /// <exception cref="IndexException">A registered physical owner is already in use.</exception>
    public static HnswIndexManager Create(BTreeIndexManager manager, IReadOnlyList<HnswIndexRegistration>? existingIndexes = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var result = new HnswIndexManager(manager);
        if (existingIndexes is null) { return result; }
        var adapters = existingIndexes.Select(item => new HnswStructure(manager.Options.Storage, item)).ToArray();
        IndexStructureDirectory.EnsureFormat(adapters);
        lock (manager.DirectoryLock)
        {
            var owners = new HashSet<ulong>();
            foreach (var adapter in adapters)
            {
                if (!owners.Add(adapter.OwnerId) || manager.Structures.ContainsOwner(adapter.OwnerId))
                { throw new IndexException(ErrorMessages.HnswOwnerInUse); }
            }
            foreach (var adapter in adapters)
            {
                result.Register(adapter.Attach(manager.Options), adapter);
            }
        }
        return result;
    }

    /// <summary>
    /// Validates graph metadata and reference dictionary roots without registering a handle or writing any pages.
    /// </summary>
    /// <param name="storage">Storage containing the registered pages.</param>
    /// <param name="registrations">All live graph registrations.</param>
    /// <exception cref="IndexFormatException">A registration has an incompatible page format.</exception>
    /// <exception cref="ArgumentNullException">The storage or registration collection is null.</exception>
    public static void EnsureFormat(Storage.Storage storage, IEnumerable<HnswIndexRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(registrations);
        IndexStructureDirectory.EnsureFormat(registrations.Select(item => new HnswStructure(storage, item)));
    }

    /// <summary>
    /// Creates an empty HNSW graph with an immutable definition in the caller's DDL bracket.
    /// </summary>
    /// <param name="transaction">The logical DDL transaction.</param>
    /// <param name="ownerId">The model's exclusively reserved physical owner.</param>
    /// <param name="name">The structure name.</param>
    /// <param name="dimension">Number of float32 coordinates, from 1 through 2,000.</param>
    /// <param name="metric">Metric used for every graph distance.</param>
    /// <param name="m">Maximum neighbors per upper layer, from 4 through 16. The base layer allows twice this number.</param>
    /// <param name="efConstruction">Construction search breadth, from m through 1,024.</param>
    /// <param name="cancellationToken">Cancels before creation.</param>
    /// <returns>The new structure.</returns>
    /// <exception cref="IndexException">The page owner already holds an index.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The owner is zero or a definition parameter is outside its range.</exception>
    /// <exception cref="ArgumentNullException">The transaction or name is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or whitespace.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<HnswIndex> CreateIndexAsync(TransactionContext transaction, ulong ownerId, string name,
        int dimension, VectorMetric metric, int m = 16, int efConstruction = 64, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfZero(ownerId);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(dimension, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dimension, 2000);
        VectorDistanceKernel.ValidateMetric(metric);
        ArgumentOutOfRangeException.ThrowIfLessThan(m, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(m, 16);
        ArgumentOutOfRangeException.ThrowIfLessThan(efConstruction, m);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(efConstruction, 1024);
        var options = _manager.Options;
        var bracket = options.TransactionSource(transaction);
        lock (_manager.DirectoryLock)
        {
            if (_manager.Structures.ContainsOwner(ownerId) || options.Storage.GetOwnerIndexPageCount(ownerId) != 0)
            { throw new IndexException(ErrorMessages.HnswOwnerInUse); }
            var index = new HnswIndex(options, HnswPages.Create(options, bracket, ownerId, name, dimension, metric, m, efConstruction));
            Register(index, new HnswStructure(options.Storage, index.Registration, index));
            IndexEventSource.Log.IndexCreated(options.Storage, ownerId, new IndexDefinition(name, IndexKind.Hnsw));
            return new(index);
        }
    }

    private void Register(HnswIndex index, HnswStructure adapter)
    {
        var registration = index.Registration;
        _manager.Structures.Add(adapter, exclusiveOwner: true);
        _indexes.Add((registration.OwnerId, registration.Name), index);
    }

    /// <summary>
    /// Detaches a structure. The model durably retires its owner and reclaims its pages after the reader horizon.
    /// </summary>
    /// <param name="transaction">The catalog transaction.</param>
    /// <param name="ownerId">The physical page owner.</param>
    /// <param name="name">The registered name.</param>
    /// <param name="cancellationToken">Cancels before detachment.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="IndexException">The registration does not exist.</exception>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask DropIndexAsync(TransactionContext transaction, ulong ownerId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_manager.DirectoryLock)
        {
            if (!_indexes.Remove((ownerId, name))) { throw new IndexException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.BTreeIndexManagerDropIndexAsyncIndex, name, ownerId)); }
            _manager.Structures.Retire(ownerId, name);
        }
        IndexEventSource.Log.IndexDropped(_manager.Options.Storage, ownerId, name);
        return default;
    }

    /// <summary>
    /// Looks up a live HNSW graph by its model catalog identity.
    /// </summary>
    /// <param name="ownerId">The physical page owner.</param>
    /// <param name="name">The registered name.</param>
    /// <param name="index">The attached structure when found.</param>
    /// <returns>True if the registration is live.</returns>
    public bool TryGetIndex(ulong ownerId, string name, out HnswIndex index)
    {
        lock (_manager.DirectoryLock) { return _indexes.TryGetValue((ownerId, name), out index!); }
    }

    /// <summary>
    /// Copies the active registrations for model catalog persistence.
    /// </summary>
    /// <returns>The live registrations.</returns>
    public IReadOnlyList<HnswIndexRegistration> ExportRegistrations()
    {
        lock (_manager.DirectoryLock) { return _indexes.Values.Select(index => index.Registration).ToArray(); }
    }

    private sealed class DebugView
    {
        public DebugView(HnswIndexManager value) { _ = value; }
    }
}

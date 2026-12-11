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
/// Registers posting structures with a database's shared maintenance directory.
/// The model persists the exported registrations and owns its DDL and reader horizons.
/// </summary>
[DebuggerDisplay("PostingIndexManager")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class PostingIndexManager
{
    private readonly BTreeIndexManager _manager;
    private readonly Dictionary<(ulong Owner, string Name), PostingIndex> _indexes = new();

    private PostingIndexManager(BTreeIndexManager manager) { _manager = manager; }

    /// <summary>
    /// Checks every supplied posting format before registering any of these structures.
    /// </summary>
    /// <param name="manager">The database manager whose maintenance grant and physical transaction resolver are shared.</param>
    /// <param name="existingIndexes">Live catalog registrations recovered by the model.</param>
    /// <returns>The posting directory.</returns>
    /// <exception cref="ArgumentNullException">The manager is null.</exception>
    /// <exception cref="IndexFormatException">A registered structure has an unsupported format.</exception>
    public static PostingIndexManager Create(BTreeIndexManager manager, IReadOnlyList<PostingIndexRegistration>? existingIndexes = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var result = new PostingIndexManager(manager);
        if (existingIndexes is null) { return result; }
        var adapters = existingIndexes.Select(item => new PostingStructure(manager.Options.Storage, item)).ToArray();
        IndexStructureDirectory.EnsureFormat(adapters);
        lock (manager.DirectoryLock)
        {
            var owners = new HashSet<ulong>();
            foreach (var adapter in adapters)
            {
                if (!owners.Add(adapter.OwnerId) || manager.Structures.ContainsOwner(adapter.OwnerId))
                { throw new IndexException(ErrorMessages.PostingOwnerInUse); }
            }
            foreach (var adapter in adapters)
            {
                result.Register(adapter.Attach(manager.Options), adapter);
            }
        }
        return result;
    }

    /// <summary>
    /// Validates posting metadata and dictionary roots without registering a handle or writing any pages.
    /// </summary>
    /// <param name="storage">Storage containing the registered pages.</param>
    /// <param name="registrations">All live posting registrations.</param>
    /// <exception cref="IndexFormatException">A registration has an incompatible page format.</exception>
    public static void EnsureFormat(Storage.Storage storage, IEnumerable<PostingIndexRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(registrations);
        IndexStructureDirectory.EnsureFormat(registrations.Select(item => new PostingStructure(storage, item)));
    }

    /// <summary>
    /// Creates an empty posting structure in the caller's DDL bracket.
    /// </summary>
    /// <param name="transaction">The logical DDL transaction.</param>
    /// <param name="ownerId">The model's exclusively reserved physical owner.</param>
    /// <param name="name">The structure name.</param>
    /// <param name="cancellationToken">Cancels before creation.</param>
    /// <returns>The new structure.</returns>
    /// <exception cref="IndexException">The page owner already holds an index.</exception>
    public ValueTask<PostingIndex> CreateIndexAsync(TransactionContext transaction, ulong ownerId, string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfZero(ownerId);
        cancellationToken.ThrowIfCancellationRequested();
        var options = _manager.Options;
        var bracket = options.TransactionSource(transaction);
        lock (_manager.DirectoryLock)
        {
            if (_manager.Structures.ContainsOwner(ownerId) || options.Storage.GetOwnerIndexPageCount(ownerId) != 0)
            { throw new IndexException(ErrorMessages.PostingOwnerInUse); }
            var index = PostingIndex.Create(options, bracket, ownerId, name);
            Register(index, new PostingStructure(options.Storage, index.Registration, index));
            IndexEventSource.Log.IndexCreated(options.Storage, ownerId, new IndexDefinition(name, IndexKind.Posting));
            return new(index);
        }
    }

    private void Register(PostingIndex index, PostingStructure adapter)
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
    /// Looks up a live posting structure by its model catalog identity.
    /// </summary>
    /// <param name="ownerId">The physical page owner.</param>
    /// <param name="name">The registered name.</param>
    /// <param name="index">The attached structure when found.</param>
    /// <returns>True if the registration is live.</returns>
    public bool TryGetIndex(ulong ownerId, string name, out PostingIndex index)
    {
        lock (_manager.DirectoryLock) { return _indexes.TryGetValue((ownerId, name), out index!); }
    }

    /// <summary>
    /// Copies the active registrations for model catalog persistence.
    /// </summary>
    /// <returns>The live registrations.</returns>
    public IReadOnlyList<PostingIndexRegistration> ExportRegistrations()
    {
        lock (_manager.DirectoryLock) { return _indexes.Values.Select(index => index.Registration).ToArray(); }
    }

    private sealed class DebugView
    {
        public DebugView(PostingIndexManager value) { _ = value; }
    }
}

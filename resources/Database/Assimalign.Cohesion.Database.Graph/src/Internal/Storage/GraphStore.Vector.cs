using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    private volatile HnswIndexManager? _vectors;

    private HnswIndexManager? VectorIndexes
    {
        get
        {
            RefreshIndexes();
            return _vectors;
        }
    }
    internal Func<string, TransactionSnapshot, GraphRecord, DatabaseVector?>? ReadVector { get; set; }
    internal int VectorVisitLimit { get; set; } = 20_000;
    internal bool HasVectorIndexes => VectorIndexes is not null;

    // One insertion at a time, including its beam, visited tables and coordinate workspace.
    internal const long VectorWorkspace = 1536 * 1024;

    private static HnswIndexRegistration VectorRegistration(BTreeIndexRegistration registration)
        => new(registration.ObjectId, treeName, registration.RootPageId);

    private HnswIndex VectorIndex(ulong owner) => VectorIndexes?.TryGetIndex(owner, treeName, out var index) == true
        ? index : throw new StorageCorruptionException(ErrorMessages.RegistrationIdentityInvalid);

    internal HnswIndex? FindVectorIndex(string name, TransactionSnapshot snapshot)
        => SearchDefinition(name, snapshot, 3) is { } found ? VectorIndex(found.Record.Id) : null;

    private async ValueTask ChangeVectorAsync(ulong owner, string name, TransactionSnapshot snapshot,
        GraphRecord record, ulong location, bool insert, TransactionContext context, TransactionSnapshot latest,
        Action<int>? charge, Action<long>? reserve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        charge?.Invoke(1);
        var read = ReadVector ?? throw new InvalidOperationException(ErrorMessages.VectorIndexUnavailable);
        if (read(name, snapshot, record) is not { } vector) { return; }
        charge?.Invoke(vector.Dimension);
        reserve?.Invoke(512); // Receipt, undo binding and ledger entry.
        var index = VectorIndex(owner);
        var bracket = ResolveStatementBracket(context);
        var receipt = insert
            ? await index.InsertAsync(bracket, latest, location, vector, token).ConfigureAwait(false)
            : await index.DeleteAsync(bracket, latest, location, token).ConfigureAwait(false);
        receipt.Record(_coordinator.VersionStore);
        AfterTextIndexMutation?.Invoke(insert ? "vector-insert" : "vector-delete");
    }

    // Enumerate the token postings at the same horizon for both backfill and exact fallback.
    internal IEnumerable<(GraphRecord Record, ulong Location)> VectorElements(string owner, bool relationship,
        TransactionSnapshot snapshot, Action visit, Action<long> reserve, CancellationToken token)
    {
        IEnumerable<ulong> elements = relationship
            ? StreamRelationshipTypes([owner], snapshot, token, visit, reserve).Select(edge => edge.Id)
            : StreamLabelIds([owner], snapshot, token, visit, reserve);
        foreach (ulong id in elements)
        {
            token.ThrowIfCancellationRequested();
            var found = Find(relationship ? (byte)2 : (byte)1, id, snapshot)!.Value;
            yield return (found.Record, found.Reference.Location);
        }
    }

    internal async ValueTask CreateVectorAsync(string name, string owner, bool relationship, int dimension,
        VectorMetric metric, TransactionContext context, Action<int> charge, Action<long> reserve, CancellationToken token)
    {
        using var mutation = await EnterMutationAsync(context, token).ConfigureAwait(false);
        var snapshot = Latest(context);
        var read = ReadVector ?? throw new InvalidOperationException(ErrorMessages.VectorIndexUnavailable);
        ulong id = ReserveIndexId();
        var definition = new GraphRecord(3, id, Label: name, PropertyKey: "", Revision: 3);
        byte[] bytes = await EncodeAsync(definition, context.Sequence).ConfigureAwait(false);
        reserve(VectorWorkspace + bytes.Length + IndexBuildLoop.ChunkSize * (128L + 4L * dimension));

        IEnumerable<(ulong Location, DatabaseVector Vector)> Entries()
        {
            foreach (var (record, location) in VectorElements(owner, relationship, snapshot, () => charge(1), reserve, token))
            {
                charge(1);
                if (read(name, snapshot, record) is not { } vector) { continue; }
                charge(dimension);
                yield return (location, vector);
            }
        }

        bool succeeded = false;
        try
        {
            IndexBuildStarted?.Invoke(id);
            await AdvanceIndexOwnerHorizonAsync(token).ConfigureAwait(false);
            ScheduleIndexReclamation(id);
            var manager = HnswIndexManager.Create(BTreeIndexManager.Create(new BTreeIndexManagerOptions
            { Storage = _storage, TransactionSource = ResolveStatementBracket }));
            var registration = new byte[34];
            registration[16] = 6;
            registration[17] = GraphRecordCodec.FormatVersion;
            BinaryPrimitives.WriteUInt64LittleEndian(registration.AsSpan(18), id);
            var (index, root, receipt) = await ApplyIndexBuildAsync(context, async bracket =>
            {
                var created = await manager.CreateIndexAsync(context, id, treeName, dimension, metric,
                    cancellationToken: token).ConfigureAwait(false);
                long page = manager.ExportRegistrations().Single().RootPageId;
                BinaryPrimitives.WriteInt64LittleEndian(registration.AsSpan(26), -page);
                BeforeIndexRegistrationInsert?.Invoke();
                return (created, page, _storage.InsertOwned(bracket, 1, registration));
            }, token).ConfigureAwait(false);
            lock (_indexRegistrySync) { _registrations[id] = (receipt.PageId, receipt.SlotIndex, -root); }
            AfterTextIndexMutation?.Invoke("build-root");

            // The negative owner receipt covers every committed chunk. The private graph
            // has no users and needs no per-element undo until publication.
            await IndexBuildLoop.RunAsync(Entries(), async (chunk, cancellation) =>
            {
                AfterTextIndexMutation?.Invoke("build-chunk-start");
                await ApplyIndexBuildAsync(context, async bracket =>
                {
                    foreach (var entry in chunk)
                    {
                        await index.InsertAsync(bracket, snapshot, entry.Location, entry.Vector, cancellation).ConfigureAwait(false);
                        AfterTextIndexMutation?.Invoke("build-entry");
                    }
                    return true;
                }, cancellation).ConfigureAwait(false);
                AfterTextIndexMutation?.Invoke("build-chunk");
            }, async cancellation =>
            {
                ulong inserted = await ApplyIndexBuildAsync(context, bracket =>
                {
                    BinaryPrimitives.WriteInt64LittleEndian(registration.AsSpan(26), root);
                    _storage.UpdateEntry(bracket, receipt.PageId, receipt.SlotIndex, registration);
                    AfterTextIndexMutation?.Invoke("publish-root");
                    ulong location = Insert(bracket, bytes, context);
                    AfterTextIndexMutation?.Invoke("publish-definition");
                    return ValueTask.FromResult(location);
                }, cancellation, publishes: true).ConfigureAwait(false);
                Add(definition, inserted, context.Sequence);
                AfterTextIndexMutation?.Invoke("build-published");
            }, token).ConfigureAwait(false);
            succeeded = true;
        }
        finally { IndexBuildStopped?.Invoke(id, succeeded); }
    }
}

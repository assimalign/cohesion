using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    private PostingIndexManager _postings = null!;

    private PostingIndexManager PostingIndexes
    {
        get
        {
            RefreshIndexes();
            return _postings;
        }
    }

    // The engine resolves the catalog generation and applies its analyzer. Storage
    // sees only the version and encoded terms, including an empty document marker.
    internal delegate (PostingTerm[] Terms, int Length)? TextReader(string name, TransactionSnapshot snapshot,
        GraphRecord record, Action<int>? visit, Action<long>? reserve, CancellationToken token);

    internal TextReader? AnalyzeText { get; set; }

    private static PostingIndexRegistration PostingRegistration(BTreeIndexRegistration registration)
        => new(registration.ObjectId, treeName, registration.RootPageId);

    private volatile bool _hasSearchIndexes;
    internal bool HasSearchIndexes
    {
        get
        {
            RefreshIndexes();
            return _hasSearchIndexes || HasPointIndexes;
        }
    }

    // Keep the accounting callbacks out of the ordinary insert closure.
    private ValueTask<ulong> ApplyInsertAsync(TransactionContext context, Func<StorageTransaction, ValueTask<ulong>> insert,
        GraphRecord record, Action<int>? visit, Action<long>? reserve, CancellationToken token)
        => HasSearchIndexes ? InsertWithSearchIndexesAsync(context, insert, record, visit, reserve, token)
            : ApplyAsync(context, insert, token);

    private ValueTask<ulong> InsertWithSearchIndexesAsync(TransactionContext context, Func<StorageTransaction, ValueTask<ulong>> insert,
        GraphRecord record, Action<int>? visit, Action<long>? reserve, CancellationToken token)
        => ApplyAsync(context, async bracket =>
        {
            ulong location = await insert(bracket).ConfigureAwait(false);
            await ApplySearchIndexesAsync(record, location, true, context, token, visit, reserve).ConfigureAwait(false);
            return location;
        }, token);

    private PostingIndex Postings(ulong owner) => PostingIndexes.TryGetIndex(owner, treeName, out var index)
        ? index : throw new StorageCorruptionException(ErrorMessages.RegistrationIdentityInvalid);

    private Found? SearchDefinition(string name, TransactionSnapshot snapshot, ulong revision)
    {
        foreach (ulong id in DefinitionIds())
        {
            if (Find(3, id, snapshot) is { } found && found.Record.Revision == revision && found.Record.Label == name) { return found; }
        }
        return null;
    }

    internal PostingIndex? FindPostings(string name, TransactionSnapshot snapshot)
        => SearchDefinition(name, snapshot, 2) is { } found ? Postings(found.Record.Id) : null;

    internal GraphRecord? PostingElement(ulong location, TransactionSnapshot snapshot) => ReadAt(location, snapshot)?.Record;

    private ValueTask ChangeSearchIndexesAsync(GraphRecord record, ulong location, bool insert, TransactionContext context,
        CancellationToken token, Action<int>? visit, Action<long>? reserve)
        => HasSearchIndexes ? ApplySearchIndexesAsync(record, location, insert, context, token, visit, reserve) : default;

    private async ValueTask ApplySearchIndexesAsync(GraphRecord record, ulong location, bool insert, TransactionContext context,
        CancellationToken token, Action<int>? visit, Action<long>? reserve)
    {
        var analyze = AnalyzeText ?? throw new InvalidOperationException(ErrorMessages.FullTextUnavailable);
        var latest = Latest(context);
        foreach (ulong id in DefinitionIds())
        {
            // A writer predating a drop maintains the pinned generation too.
            // Resolve by owner before looking up the possibly reused name.
            var snapshot = latest;
            var definition = Find(3, id, snapshot);
            if (definition is null && context.IsolationLevel == IsolationLevel.Snapshot)
            {
                snapshot = context.Snapshot;
                definition = Find(3, id, snapshot);
            }
            if (definition is { Record.Revision: 4 } point)
            {
                if (PointKey(point.Record.Label!, snapshot, record) is not { } key) { continue; }
                visit?.Invoke(1);
                reserve?.Invoke(256);
                if (insert) { await InsertIndexAsync(id, key, location, context, token).ConfigureAwait(false); }
                else { await DeleteIndexEntryAsync(id, key, location, context, token).ConfigureAwait(false); }
                AfterTextIndexMutation?.Invoke(insert ? "point-insert" : "point-delete");
                continue;
            }
            if (definition is { Record.Revision: 3 } vector)
            {
                await ChangeVectorAsync(id, vector.Record.Label!, snapshot, record, location, insert, context, latest,
                    visit, reserve, token).ConfigureAwait(false);
                continue;
            }
            if (definition is not { Record.Revision: 2 } found) { continue; }
            if (analyze(found.Record.Label!, snapshot, record, visit, reserve, token) is not { } text) { continue; }
            var index = Postings(id);
            var bracket = ResolveStatementBracket(context);
            var receipt = insert
                ? await index.InsertAsync(bracket, latest, location, text.Length, text.Terms, token).ConfigureAwait(false)
                : await index.DeleteAsync(bracket, latest, location, text.Terms, token).ConfigureAwait(false);
            receipt.Record(_coordinator.VersionStore);
            AfterTextIndexMutation?.Invoke(insert ? "posting-insert" : "posting-delete");
        }
    }

    internal async ValueTask DropSearchIndexAsync(string name, ulong revision, TransactionContext context, CancellationToken token)
    {
        using var mutation = await EnterMutationAsync(context, token).ConfigureAwait(false);
        var found = SearchDefinition(name, context.Snapshot, revision) ?? throw new StorageCorruptionException(ErrorMessages.RegistrationIdentityInvalid);
        EnsureUnchanged(3, found.Record.Id, context);
        await ApplyAsync(context, bracket =>
        {
            Tombstone(bracket, found.Reference, context);
            return ValueTask.FromResult(true);
        }, token).ConfigureAwait(false);
        ScheduleIndexReclamation(found.Record.Id);
    }

    internal async ValueTask CreateFullTextAsync(string name, IReadOnlyList<string> owners, bool relationship,
        TransactionContext context, Action<int> visit, Action<long> reserve, Func<long, bool> tryReserve, CancellationToken token)
    {
        using var mutation = await EnterMutationAsync(context, token).ConfigureAwait(false);
        var snapshot = Latest(context);
        var analyze = AnalyzeText ?? throw new InvalidOperationException(ErrorMessages.FullTextUnavailable);
        ulong id = ReserveIndexId();
        // A kind-3 posting marker carries the ordinal catalog name and an empty key.
        var definition = new GraphRecord(3, id, Label: name, PropertyKey: "", Revision: 2);
        byte[] bytes = await EncodeAsync(definition, context.Sequence).ConfigureAwait(false);
        reserve(192 * 1024L + bytes.Length);
        // The bulk writer starts after the source ranges close. Its leaf
        // buffer can cover one page of their combined cursor reservations.
        long shared = Storage.Units.Page.Size;
        void ReserveSource(long amount)
        {
            long covered = Math.Min(amount, shared);
            shared -= covered;
            if (amount > covered) { reserve(amount - covered); }
        }

        var documents = new List<(ulong Reference, int Length)>();
        var postings = new List<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)>();
        long highWater = 0, extraction = 0;
        void Workspace(long amount)
        {
            extraction += amount;
            if (extraction > highWater) { reserve(extraction - highWater); highWater = extraction; }
        }
        void Stage(byte kind, ulong element)
        {
            var found = Find(kind, element, snapshot)!.Value;
            extraction = 0;
            if (analyze(name, snapshot, found.Record, visit, Workspace, token) is not { } text) { return; }
            ulong location = found.Reference.Location;
            reserve(64);
            documents.Add((location, text.Length));
            foreach (var term in text.Terms)
            {
                reserve(192L + term.Term.Length + term.Payload.Length);
                postings.Add((term.Term, location, term.Payload));
            }
        }
        if (relationship)
        {
            foreach (var edge in StreamRelationshipTypes(owners, snapshot, token, () => visit(1), ReserveSource)) { Stage(2, edge.Id); }
        }
        else
        {
            foreach (ulong node in StreamLabelIds(owners, snapshot, token, () => visit(1), ReserveSource)) { Stage(1, node); }
        }
        documents.Sort(static (left, right) => left.Reference.CompareTo(right.Reference));
        postings.Sort(static (left, right) =>
        {
            int order = left.Term.CompareTo(right.Term);
            return order != 0 ? order : left.Reference.CompareTo(right.Reference);
        });

        bool succeeded = false;
        try
        {
            IndexBuildStarted?.Invoke(id);
            await AdvanceIndexOwnerHorizonAsync(token).ConfigureAwait(false);
            ScheduleIndexReclamation(id);
            var manager = PostingIndexManager.Create(BTreeIndexManager.Create(new BTreeIndexManagerOptions
            { Storage = _storage, TransactionSource = ResolveStatementBracket }));
            var registration = new byte[34];
            registration[16] = 5;
            registration[17] = GraphRecordCodec.FormatVersion;
            BinaryPrimitives.WriteUInt64LittleEndian(registration.AsSpan(18), id);
            var (index, root, receipt) = await ApplyIndexBuildAsync(context, async bracket =>
            {
                var created = await manager.CreateIndexAsync(context, id, treeName, token).ConfigureAwait(false);
                long page = manager.ExportRegistrations().Single().RootPageId;
                BinaryPrimitives.WriteInt64LittleEndian(registration.AsSpan(26), -page);
                BeforeIndexRegistrationInsert?.Invoke();
                return (created, page, _storage.InsertOwned(bracket, 1, registration));
            }, token).ConfigureAwait(false);
            lock (_indexRegistrySync) { _registrations[id] = (receipt.PageId, receipt.SlotIndex, -root); }
            AfterTextIndexMutation?.Invoke("build-root");

            var admission = TransactionCheckpointInterlock.ForStorage(_storage);
            using var build = index.BulkBuild(context.Snapshot, documents, postings, tryReserve, token).GetEnumerator();
            while (true)
            {
                AfterTextIndexMutation?.Invoke("build-chunk-start");
                using (admission.Enter("PostingBuild", (long)id, token))
                {
                    if (!build.MoveNext()) { break; }
                }
                AfterTextIndexMutation?.Invoke("build-chunk");
            }
            AfterTextIndexMutation?.Invoke("build-installed");
            // Publication is atomic with the positive root. The catalog and
            // physical marker share the still-uncommitted DDL creator.
            ulong inserted = await ApplyIndexBuildAsync(context, bracket =>
            {
                BinaryPrimitives.WriteInt64LittleEndian(registration.AsSpan(26), root);
                _storage.UpdateEntry(bracket, receipt.PageId, receipt.SlotIndex, registration);
                AfterTextIndexMutation?.Invoke("publish-root");
                ulong location = Insert(bracket, bytes, context);
                AfterTextIndexMutation?.Invoke("publish-definition");
                return ValueTask.FromResult(location);
            }, token, publishes: true).ConfigureAwait(false);
            Add(definition, inserted, context.Sequence);
            AfterTextIndexMutation?.Invoke("build-published");
            succeeded = true;
        }
        finally { IndexBuildStopped?.Invoke(id, succeeded); }
    }
}

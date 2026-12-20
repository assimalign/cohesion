using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    internal Action? IndexReclamationRequested { get; set; }
    internal Action<ulong>? IndexBuildStarted { get; set; }
    internal Action<ulong, bool>? IndexBuildFinished { get; set; }
    internal string EngineName { get; set; } = string.Empty;
    private readonly HashSet<ulong> _buildingIndexes = new();
    private ImmutableHashSet<ulong> _retiringIndexOwners = ImmutableHashSet<ulong>.Empty;
    internal void BeginIndexBuild(ulong owner)
    {
        bool began;
        lock (_sync) { began = _buildingIndexes.Add(owner); }
        if (began) { IndexBuildStarted?.Invoke(owner); }
    }
    internal void EndIndexBuild(ulong owner, bool succeeded)
    {
        bool ended;
        lock (_sync) { ended = _buildingIndexes.Remove(owner); }
        if (ended) { IndexBuildFinished?.Invoke(owner, succeeded); }
    }
    internal Func<BTreeIndexRegistration, ulong>? IndexPageOwner { get; set; }
    internal Func<BTreeIndexRegistration, bool>? IndexOwnerKnown { get; set; }
    internal ulong NextReservedIdentity { get { lock (_sync) { return _nextObjectId; } } }
    internal bool IsOwnerPrepared(ulong owner)
    { lock (_sync) { return _preparedTruncateOwners.Contains(owner); } }
    internal bool IsOwnerRetiring(ulong owner)
        => Volatile.Read(ref _retiringIndexOwners).Contains(owner);

    internal void WaitForIndexAdmission(CancellationToken token)
    {
        using var admission = TransactionCheckpointInterlock.ForStorage(_storage)
            .Enter("SqlIndexBuild", cancellationToken: token);
    }
    // Old snapshot descriptions can still read the same physical layout. Weak
    // keys avoid retaining one description per owner-keeping publication forever.
    private readonly ConditionalWeakTable<SqlCatalogTable, object> _keptReadVersions = new();
    private readonly Dictionary<TransactionSequence, ulong[]> _indexRetirementsPublishing = new();

    private SqlCatalogTable[] PrepareKeptReadVersions(IReadOnlyList<SqlCatalogTable> kept)
    {
        if (kept.Count == 0) { return []; }
        var added = kept.Select(table => _tables[(table.Schema, table.Name)].Table)
            .Where(previous => !_keptReadVersions.TryGetValue(previous, out _)).ToArray();
        try
        {
            foreach (var previous in added)
            { _keptReadVersions.Add(previous, new object()); }
            return added;
        }
        catch
        {
            foreach (var previous in added) { _keptReadVersions.Remove(previous); }
            throw;
        }
    }

    private bool IsKeptReadVersion(SqlCatalogTable table)
        => _keptReadVersions.TryGetValue(table, out _) &&
            (_tables.TryGetValue((table.Schema, table.Name), out var live) && live.Table.ObjectId == table.ObjectId ||
                _pendingReclamations.ContainsKey(table.ObjectId));

    internal ulong ReserveIndexTreeOwner(ulong tableId, CancellationToken token)
    {
        lock (_sync)
        {
            var table = FindTableByObjectId(tableId);
            return ReserveTreeOwner(table?.Schema ?? "dbo", table?.Name ?? "index", token);
        }
    }

    private ulong ReserveTreeOwner(string schema, string name, CancellationToken token)
    {
        lock (_sync)
        {
            ThrowIfOffline();
            token.ThrowIfCancellationRequested();
            ulong owner = _nextObjectId;
            using var admission = TransactionCheckpointInterlock.ForStorage(_storage)
                .Enter("SqlCatalog", unchecked((long)owner), token, waitForAdmission: false);
            using var transaction = _storage.BeginTransaction("SqlCatalog", unchecked((long)owner));
            var location = _storage.InsertRow(transaction, owner, SqlReclamationRecord.Encode(owner, schema, name));
            var counter = PersistCounter(transaction, checked(owner + 1), _ddlGeneration);
            var intent = new SqlReclamationIntent(location.PageId, location.SlotIndex);
            _pendingReclamations.EnsureCapacity(_pendingReclamations.Count + 1);
            _preparedTruncateOwners.EnsureCapacity(_preparedTruncateOwners.Count + 1);
            transaction.Commit();
            // The intent and all preceding table identities must precede any durable tree page.
            _pendingReservationLsn = 0;
            _pendingReclamations.Add(owner, intent);
            _preparedTruncateOwners.Add(owner);
            _counterLocation = counter;
            _nextObjectId = owner + 1;
            return owner;
        }
    }

    // Clear abandonment intents in the SAME durable publication as the registrations.
    private Action StageTreePublications(StorageTransaction transaction, IReadOnlyList<BTreeIndexRegistration> registrations,
        out ulong[] publishedOwners)
    {
        var owners = registrations.Select(registration => IndexPageOwner?.Invoke(registration) ?? registration.ObjectId)
            .Where(owner => _preparedTruncateOwners.Contains(owner)).Distinct().ToArray();
        publishedOwners = owners;
        foreach (ulong owner in owners)
        {
            var intent = _pendingReclamations[owner];
            _storage.DeleteRow(transaction, intent.PageId, intent.SlotIndex);
        }
        return () =>
        {
            foreach (ulong owner in owners)
            {
                _pendingReclamations.Remove(owner);
                _preparedTruncateOwners.Remove(owner);
            }
        };
    }

    // Alternate tree owners use kind 14 unchanged. Stage retirement in exactly the
    // same transaction that removes their registration, for every SQL DDL path.
    private Action StageIndexRetirements(StorageTransaction transaction, IEnumerable<BTreeIndexRegistration> removed, int additionalOwners = 0,
        TransactionSequence? publicationMarker = null)
    {
        var intents = removed.Select(tree =>
        {
            var table = FindTableByObjectId(tree.ObjectId)!;
            ulong owner = PhysicalIndexOwner(tree);
            var location = _storage.InsertRow(transaction, owner, SqlReclamationRecord.Encode(owner, table.Schema, table.Name));
            return (Owner: owner, Intent: new SqlReclamationIntent(location.PageId, location.SlotIndex));
        }).ToArray();
        _pendingReclamations.EnsureCapacity(_pendingReclamations.Count + intents.Length + additionalOwners);
        ulong[] hidden = publicationMarker is null ? [] : intents.Select(item => item.Owner).ToArray();
        if (hidden.Length != 0)
        {
            _truncateRetirementsPublishing.EnsureCapacity(_truncateRetirementsPublishing.Count + hidden.Length + additionalOwners);
            _indexRetirementsPublishing.EnsureCapacity(_indexRetirementsPublishing.Count + 1);
        }
        var retiringOwners = _retiringIndexOwners.Union(intents.Select(item => item.Owner));
        return () =>
        {
            foreach (var item in intents) { _pendingReclamations.Add(item.Owner, item.Intent); }
            Volatile.Write(ref _retiringIndexOwners, retiringOwners);
            if (hidden.Length != 0)
            {
                foreach (ulong owner in hidden) { _truncateRetirementsPublishing.Add(owner); }
                _indexRetirementsPublishing.Add(publicationMarker!.Value, hidden);
            }
        };
    }
}

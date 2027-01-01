using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlCatalog
{
    // Slot reuse and relocation make scan order unsuitable for deciding which index to probe first.
    private const int indexRegistrationKind = 3;
    private sealed record RegistrationSlot(BTreeIndexRegistration Registration, ulong Owner, ulong Order, bool IsClustered,
        (PageId PageId, int SlotIndex) Location);

    private readonly Dictionary<(ulong TableObjectId, string Name), RegistrationSlot> _registrations = new(IndexNameComparer.Instance);
    private ulong _lastRegistrationOrder;
    private IReadOnlyList<BTreeIndexRegistration>? _registrationSnapshot;

    internal ulong PhysicalIndexOwner(BTreeIndexRegistration registration)
        => _registrations[(registration.ObjectId, registration.Definition.Name)].Owner;

    // Registration snapshots can be stale or contain unrelated
    // builds. Validate exactly one live root per published description under _writer.
    private BTreeIndexRegistration[] PublishedTrees(IReadOnlyList<BTreeIndexRegistration> registrations,
        IReadOnlyList<SqlCatalogIndex> indexes)
    {
        if (indexes.Count == 0) { return []; }
        // A single root and its description need no temporary directory.
        if (indexes.Count == 1 && registrations.Count == 1)
        {
            var index = indexes[0];
            var tree = registrations[0];
            bool matchesName = IndexNameComparer.Instance.Equals((index.TableObjectId, index.Name),
                (tree.ObjectId, tree.Definition.Name));
            return [Validate(index, matchesName ? tree : null)];
        }
        var matches = new Dictionary<(ulong, string), BTreeIndexRegistration?>(IndexNameComparer.Instance);
        foreach (var registration in registrations)
        {
            var key = (registration.ObjectId, registration.Definition.Name);
            if (!matches.TryAdd(key, registration)) { matches[key] = null; }
        }

        var result = new BTreeIndexRegistration[indexes.Count];
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            matches.Remove((index.TableObjectId, index.Name), out var tree);
            result[i] = Validate(index, tree);
        }
        return result;

        BTreeIndexRegistration Validate(SqlCatalogIndex index, BTreeIndexRegistration? tree)
        {
            if (tree is null || tree.Definition.IsUnique != index.IsUnique || tree.Definition.Kind != index.Kind ||
                tree.RootPageId <= 0 || IndexPageOwner?.Invoke(tree) is not ulong owner ||
                owner == 0 || owner == index.TableObjectId || IndexOwnerKnown?.Invoke(tree) != true ||
                _pendingReclamations.ContainsKey(owner) && !_preparedTruncateOwners.Contains(owner))
            {
                throw new SqlCatalogException("CS05060", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.MergePublishedRegistrationsSqlCatalog, index.Name));
            }
            return tree;
        }
    }

    // Called inside the description transaction. Kept trees retain both their
    // slots and their positions. A new tree under a retained name keeps its
    // position too. No unrelated registration participates in this publication.
    private Action StageRegistrations(StorageTransaction transaction, IReadOnlyList<IndexSlot> previous,
        IReadOnlyList<BTreeIndexRegistration> published, IReadOnlyList<SqlCatalogIndex>? descriptions = null,
        int additionalOwners = 0, TransactionSequence? marker = null)
    {
        if (previous.Count == 0 && published.Count == 0) { return static () => { }; }
        var retained = previous.Count == 0 || published.Count == 0 ? null : published.Select(tree => tree.RootPageId).ToHashSet();
        var removed = new List<BTreeIndexRegistration>();
        foreach (var slot in previous)
        {
            var old = _registrations[(slot.Index.TableObjectId, slot.Index.Name)];
            if (retained?.Contains(old.Registration.RootPageId) == true) { continue; }
            _storage.DeleteCatalogRecord(transaction, old.Location.PageId, old.Location.SlotIndex);
            removed.Add(old.Registration);
        }

        var retire = StageIndexRetirements(transaction, removed, additionalOwners, marker);
        ulong lastOrder = _lastRegistrationOrder;
        var additions = new List<RegistrationSlot>(published.Count);
        for (int i = 0; i < published.Count; i++)
        {
            var tree = published[i];
            bool clustered = descriptions![i].IsClustered;
            _registrations.TryGetValue((tree.ObjectId, tree.Definition.Name), out var old);
            if (old?.Registration.RootPageId == tree.RootPageId) { continue; }
            ulong order = old?.Order ?? checked(++lastOrder);
            ulong owner = IndexPageOwner!(tree);
            if (descriptions[i].IsRowNumber) { descriptions[i].RowNumberOwner = owner; }
            var record = new DatabaseKeyWriter().AppendInt32(indexRegistrationKind)
                .AppendInt64((long)order).AppendInt64((long)tree.ObjectId)
                .AppendString(tree.Definition.Name, Collation.Binary)
                .AppendInt8((sbyte)tree.Definition.Kind)
                .AppendBoolean(tree.Definition.IsUnique).AppendBoolean(clustered).AppendInt64(tree.RootPageId)
                .AppendInt64((long)owner).ToArray();
            var location = _storage.WriteCatalogRecord(transaction, null, EnsureStorable(record,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogIndexSubject, tree.Definition.Name)));
            additions.Add(new RegistrationSlot(tree, owner, order, clustered, location));
        }

        lock (_sync)
        {
            _registrations.EnsureCapacity(_registrations.Count + additions.Count);
        }
        return () =>
        {
            retire();
            foreach (var tree in removed) { _registrations.Remove((tree.ObjectId, tree.Definition.Name)); }
            foreach (var slot in additions)
            {
                var tree = slot.Registration;
                _registrations.Add((tree.ObjectId, tree.Definition.Name), slot);
            }
            _lastRegistrationOrder = lastOrder;
            _registrationSnapshot = null;
        };
    }

    private void LoadRegistration(ref DatabaseKeyReader reader, (PageId PageId, int SlotIndex) location)
    {
        ulong order = (ulong)reader.ReadInt64();
        ulong table = (ulong)reader.ReadInt64();
        string name = reader.ReadString(out _);
        var kind = (IndexKind)reader.ReadInt8();
        bool unique = reader.ReadBoolean();
        bool clustered = reader.ReadBoolean();
        long root = reader.ReadInt64();
        ulong owner = (ulong)reader.ReadInt64();
        var tree = new BTreeIndexRegistration(table, new IndexDefinition(name, kind, unique), root);
        if (!reader.IsAtEnd || order == 0 || table is 0 or ulong.MaxValue || kind is not (IndexKind.BTree or IndexKind.Posting) || root <= 0 ||
            owner is 0 or ulong.MaxValue || owner == table || !_registrations.TryAdd((table, name), new RegistrationSlot(tree, owner, order, clustered, location)))
        {
            throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid);
        }
        _lastRegistrationOrder = Math.Max(_lastRegistrationOrder, order);
    }

    // At most eight stable byte passes, independent of gaps left by DROP.
    // Only open and explicit directory reads materialize the complete order.
    private IReadOnlyList<BTreeIndexRegistration> RegistrationSnapshot()
    {
        if (_registrationSnapshot is not null) { return _registrationSnapshot; }
        if (_registrations.Count == 0) { return []; }
        var slots = _registrations.Values.ToArray();
        var buffer = new RegistrationSlot[slots.Length];
        Span<int> positions = stackalloc int[256];
        for (int shift = 0; shift < 64 && (_lastRegistrationOrder >> shift) != 0; shift += 8)
        {
            positions.Clear();
            foreach (var slot in slots) { positions[(byte)(slot.Order >> shift)]++; }
            int start = 0;
            for (int i = 0; i < positions.Length; i++)
            {
                int count = positions[i];
                positions[i] = start;
                start += count;
            }
            foreach (var slot in slots) { buffer[positions[(byte)(slot.Order >> shift)]++] = slot; }
            (slots, buffer) = (buffer, slots);
        }
        var result = new BTreeIndexRegistration[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            if (i > 0 && slots[i].Order == slots[i - 1].Order)
            { throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid); }
            result[i] = slots[i].Registration;
        }
        return _registrationSnapshot = Array.AsReadOnly(result);
    }
}

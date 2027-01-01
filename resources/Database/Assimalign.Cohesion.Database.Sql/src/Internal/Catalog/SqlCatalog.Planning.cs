using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlCatalog
{
    private readonly Dictionary<ulong, SqlCatalogIndex[]> _tableIndexes = new();
    private readonly Dictionary<ulong, SqlCatalogIndex[]> _planningIndexes = new();

    // A concurrent rename may replace both records, keeping the object id and
    // index name. Only build an ordinal map for a pair from one generation.
    internal bool IsCurrent(SqlCatalogTable table, SqlCatalogIndex index)
    {
        lock (_sync)
        {
            ThrowIfOffline();
            return _tables.TryGetValue((table.Schema, table.Name), out var owner) && ReferenceEquals(owner.Table, table) &&
                _indexes.TryGetValue((table.ObjectId, index.Name), out var slot) && ReferenceEquals(slot.Index, index);
        }
    }

    internal IReadOnlyList<SqlCatalogIndex> GetPlanningIndexes(ulong tableObjectId)
    {
        lock (_sync)
        {
            ThrowIfOffline();
            if (!_tableIndexes.TryGetValue(tableObjectId, out var indexes)) { return []; }
            if (indexes.Length < 2) { return indexes; }
            if (!_planningIndexes.TryGetValue(tableObjectId, out var sorted))
            {
                sorted = (SqlCatalogIndex[])indexes.Clone();
                Array.Sort(sorted, static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
                _planningIndexes.Add(tableObjectId, sorted);
            }
            return sorted;
        }
    }

    // Descriptions and registrations may be encountered in either order. Join
    // them once after the scan, before the database can attach any trees.
    private void LoadIndexDirectory()
    {
        var roots = new HashSet<long>();
        var owners = new HashSet<ulong>();
        if (_registrations.Count != _indexes.Count)
        { throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid); }
        foreach (var group in RegistrationSnapshot().GroupBy(tree => tree.ObjectId))
        {
            var indexes = new SqlCatalogIndex[group.Count()];
            int position = 0;
            foreach (var tree in group)
            {
                if (!_tableNames.ContainsKey(group.Key) ||
                    !_indexes.TryGetValue((group.Key, tree.Definition.Name), out var slot) ||
                    slot.Index.IsClustered != _registrations[(group.Key, tree.Definition.Name)].IsClustered ||
                    slot.Index.Kind != tree.Definition.Kind || slot.Index.IsUnique != tree.Definition.IsUnique || !roots.Add(tree.RootPageId) ||
                    !owners.Add(PhysicalIndexOwner(tree)))
                { throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid); }
                if (slot.Index.Spatial is { } spatial &&
                    !spatial.Accepts(FindTableByObjectId(group.Key)?.FindColumn(slot.Index.ColumnNames[0])))
                { throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid); }
                indexes[position++] = slot.Index;
            }
            var table = FindTableByObjectId(group.Key)!;
            foreach (var index in indexes)
            {
                if (!index.IsClustered) { continue; }
                if (table.ClusteredIndex is not null)
                { throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid); }
                table.ClusteredIndex = index;
            }
            var numbers = Array.Find(indexes, index => index.IsRowNumber);
            bool required = table.ClusteredIndex is not null && indexes.Any(index => index.Posting is not null);
            if (required != (numbers is not null))
            { throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid); }
            if (numbers is not null)
            {
                numbers.RowNumberOwner = _registrations[(group.Key, numbers.Name)].Owner;
                table.RowNumberIndex = numbers;
                indexes = Array.FindAll(indexes, index => !index.IsRowNumber);
            }
            _tableIndexes.Add(group.Key, indexes);
        }

        // Standalone catalogs can describe a table before any physical storage exists.
        // The engine stamps its catalog before accepting DDL and publishes keys atomically.
        if (_formatLocation is not null)
        {
            foreach (var slot in _tables.Values)
            {
                var table = slot.Table;
                if (table.PrimaryKeyColumns.Count != 0 &&
                    (!_tableIndexes.TryGetValue(table.ObjectId, out var indexes) || !indexes.Any(index => index.IsPrimaryKey)))
                {
                    throw new SqlCatalogException("CS06059", ErrorMessages.IndexRegistrationInvalid);
                }
            }
        }
    }

    private IEnumerable<IndexSlot> IndexSlots(ulong tableObjectId)
    {
        if (_tableIndexes.TryGetValue(tableObjectId, out var indexes))
        {
            foreach (var index in indexes) { yield return _indexes[(tableObjectId, index.Name)]; }
        }
    }

    private IEnumerable<IndexSlot> AllIndexSlots(ulong tableObjectId)
    {
        if (!_tableIndexes.TryGetValue(tableObjectId, out var indexes)) { yield break; }
        foreach (var index in FindTableByObjectId(tableObjectId)!.AllIndexes(indexes))
        { yield return _indexes[(tableObjectId, index.Name)]; }
    }

    private void RemoveTableIndexes(ulong tableObjectId)
    {
        if (!_tableIndexes.Remove(tableObjectId, out var indexes)) { return; }
        _planningIndexes.Remove(tableObjectId);
        _indexes.Remove((tableObjectId, string.Empty));
        foreach (var index in indexes) { _indexes.Remove((tableObjectId, index.Name)); }
    }

    private void SetIndexSlot(IndexSlot slot)
    {
        var index = slot.Index;
        _indexes[(index.TableObjectId, index.Name)] = slot;
        if (index.IsRowNumber) { return; }
        _tableIndexes.TryGetValue(index.TableObjectId, out var previous);
        previous ??= [];
        int position = Array.FindIndex(previous, item => string.Equals(item.Name, index.Name, StringComparison.OrdinalIgnoreCase));
        var next = new SqlCatalogIndex[previous.Length + (position < 0 ? 1 : 0)];
        previous.CopyTo(next, 0);
        next[position < 0 ? previous.Length : position] = index;
        _tableIndexes[index.TableObjectId] = next;
        _planningIndexes.Remove(index.TableObjectId);
    }

    private void RemoveIndexSlot((ulong TableObjectId, string Name) key)
    {
        if (!_indexes.Remove(key) || key.Name.Length == 0) { return; }
        _planningIndexes.Remove(key.TableObjectId);
        var previous = _tableIndexes[key.TableObjectId];
        if (previous.Length == 1) { _tableIndexes.Remove(key.TableObjectId); return; }
        var next = new SqlCatalogIndex[previous.Length - 1];
        int destination = 0;
        foreach (var index in previous)
        { if (!string.Equals(index.Name, key.Name, StringComparison.OrdinalIgnoreCase)) { next[destination++] = index; } }
        _tableIndexes[key.TableObjectId] = next;
    }

    // Planning's ordinary join fast path must not allocate GetIndexes' result list
    // merely to discover that there is no partial index. No metadata is exposed.
    internal bool ContainsPartialIndex(ulong tableObjectId)
    {
        lock (_sync)
        {
            ThrowIfOffline();
            if (_tableIndexes.TryGetValue(tableObjectId, out var indexes))
            {
                foreach (var index in indexes) { if (index.Predicate is not null) { return true; } }
            }
            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// A statement binds names against its catalog image and reads the rows of its snapshot. When
// the snapshot predates a TRUNCATE or a rewrite, the rows are in a retired physical owner, so the
// statement sees that owner under the description the image has now: the present table name and
// column names over the retired owner's identity and physical layout.
internal sealed partial class SqlCatalog
{
    // Both tables are weak. A derived image lives while the image it was made from lives, and a
    // shown description while the derived image that holds it lives. Statements hold their image
    // until they end; the catalog lets go of its own image at the next publication.
    private readonly ConditionalWeakTable<SqlCatalogSnapshot, ShownImages> _shownImages = new();
    private readonly ConditionalWeakTable<SqlCatalogTable, ShownOwner> _shownOwners = new();

    // Runs under _sync. Every table of the image is read from the earliest owner its chain of
    // replacements reaches through markers the snapshot cannot see. Markers are serialized, so
    // the chain stops at the first link the snapshot sees.
    private SqlCatalogSnapshot? ShowRetiredOwners(TransactionSnapshot snapshot, SqlCatalogSnapshot? image)
    {
        Dictionary<ulong, ulong>? predecessors = null;
        foreach (var retired in _orderedTruncations)
        {
            if (retired.ReplacementObjectId == 0 || snapshot.IsVisible(retired.Marker)) { continue; }
            (predecessors ??= new()).Add(retired.ReplacementObjectId, retired.ObjectId);
        }
        if (predecessors is null) { return image; }
        var basis = image ?? CaptureSnapshot();
        ulong[]? owners = null;
        for (int index = 0; index < basis.Tables.Count; index++)
        {
            ulong current = basis.Tables[index].ObjectId, owner = current;
            while (predecessors.TryGetValue(owner, out ulong previous)) { owner = previous; }
            if (owner == current) { continue; }
            owners ??= new ulong[basis.Tables.Count];
            owners[index] = owner;
        }
        // A retired owner whose chain ends at no table of the image (the table was dropped) has
        // no name in it, so nothing shows it.
        if (owners is null) { return image; }
        var shown = _shownImages.GetOrCreateValue(basis);
        foreach (var entry in shown.Images)
        {
            if (entry.Owners.AsSpan().SequenceEqual(owners)) { return entry.Image; }
        }
        // An owner set that names a reclaimed owner belongs to no open snapshot. The rest are
        // bounded by the retirements that open snapshots can still predate.
        shown.Images.RemoveAll(entry => Array.Exists(entry.Owners, owner => owner != 0 && !_truncatedTables.ContainsKey(owner)));
        var derived = ShowRetiredOwners(basis, owners, predecessors);
        shown.Images.Add((owners, derived));
        return derived;
    }

    private SqlCatalogSnapshot ShowRetiredOwners(SqlCatalogSnapshot basis, ulong[] owners, Dictionary<ulong, ulong> predecessors)
    {
        var tables = new List<SqlCatalogTable>(basis.Tables.Count);
        var indexes = new List<SqlCatalogIndex>();
        var shownIds = new Dictionary<ulong, ulong>();
        for (int index = 0; index < basis.Tables.Count; index++)
        {
            var table = basis.Tables[index];
            if (owners[index] == 0)
            {
                tables.Add(table);
                indexes.AddRange(basis.GetIndexes(table.ObjectId));
                continue;
            }
            shownIds.Add(table.ObjectId, owners[index]);
            if (ShowOwner(table, owners[index], predecessors, indexes) is { } shownTable) { tables.Add(shownTable); }
        }
        // Views keep their present text. Their table and column identities move to the owner
        // the rows come from, so the binder's ownership checks accept the shown description.
        Dictionary<string, string>? columnKeys = null;
        var views = new SqlCatalogView[basis.Views.Count];
        for (int index = 0; index < views.Length; index++)
        {
            var view = basis.Views[index];
            if (!HasShownDependency(view, shownIds)) { views[index] = view; continue; }
            columnKeys ??= ShownColumnKeys(basis, shownIds);
            var tableDependencies = new ulong[view.TableDependencies.Count];
            for (int at = 0; at < tableDependencies.Length; at++)
            {
                ulong id = view.TableDependencies[at];
                tableDependencies[at] = shownIds.TryGetValue(id, out ulong owner) ? owner : id;
            }
            var dependencies = new string[view.Dependencies.Count];
            for (int at = 0; at < dependencies.Length; at++)
            {
                string key = view.Dependencies[at];
                dependencies[at] = columnKeys.TryGetValue(key, out string? shownKey) ? shownKey : key;
            }
            views[index] = new SqlCatalogView(view.Schema, view.Name, view.Definition, view.Columns, tableDependencies,
                dependencies, view.FunctionCalls, view.Owner, view.OwningSchema);
        }
        var sequences = new SqlCatalogSequence[basis.Sequences.Count];
        for (int index = 0; index < sequences.Length; index++)
        {
            var sequence = basis.Sequences[index];
            sequences[index] = shownIds.TryGetValue(sequence.OwnerTableId, out ulong owner)
                ? new SqlCatalogSequence(sequence.ObjectId, sequence.Schema, sequence.Name, sequence.Options, owner,
                    sequence.OwnerColumn, sequence.IsIdentity)
                : sequence;
        }
        return new SqlCatalogSnapshot(tables, indexes, basis.DefaultCollation, basis.Functions, basis.Domains, basis.Namespaces, views)
        {
            Sequences = Array.AsReadOnly(sequences),
        };
    }

    // Shows one retired owner under the present description of the table that replaced it, or
    // returns null when none of its columns is known to the snapshot.
    private SqlCatalogTable? ShowOwner(SqlCatalogTable table, ulong owner, Dictionary<ulong, ulong> predecessors, List<SqlCatalogIndex> indexes)
    {
        // Newest link first: the owner each description replaced and the replacement as published.
        var links = new List<(SqlCatalogTable Before, SqlCatalogTable Replacement)>();
        for (ulong current = table.ObjectId; current != owner;)
        {
            current = predecessors[current];
            var retired = _truncatedTables[current];
            links.Add((RetiredTable(retired.Before, current), retired.Replacement!));
        }
        var stored = links[^1].Before;
        var mapped = new List<(int Physical, SqlCatalogColumn Column)>(table.Columns.Count);
        var added = new List<SqlCatalogColumn>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool madeByRewrite = false;
        for (int ordinal = 0; ordinal < table.Columns.Count; ordinal++)
        {
            var column = table.Columns[ordinal];
            int physical = table.GetPhysicalOrdinal(ordinal);
            var source = column;
            bool isAdded = false, hidden = false;
            foreach (var (before, replacement) in links)
            {
                // A physical ordinal past the published replacement was added to that owner
                // later: the older rows store nothing for it and read its missing value.
                if (physical >= replacement.PhysicalColumnCount) { isAdded = true; break; }
                // Publication keeps column names. A name the replaced owner did not have was made
                // by the rewrite, whose values do not exist for an older snapshot.
                int found = ColumnOrdinal(before, ColumnNameAt(replacement, physical));
                if (found < 0) { hidden = true; break; }
                physical = before.GetPhysicalOrdinal(found);
                source = before.Columns[found];
            }
            if (hidden) { madeByRewrite = true; continue; }
            // A virtual column is computed from the row with its present expression. One that was
            // added after a column the rewrite made may read that column, so it is left out too.
            if (column.IsVirtual && madeByRewrite) { continue; }
            var shown = column.IsVirtual ? column : source.ShownAs(column);
            if (isAdded) { added.Add(shown); }
            else
            {
                mapped.Add((physical, shown));
                names[source.Name] = column.Name;
            }
        }
        if (mapped.Count + added.Count == 0) { return null; }
        mapped.Sort((left, right) => left.Physical.CompareTo(right.Physical));
        var retiredIndexes = _truncatedTables[owner].Before.GetIndexes(owner);
        if (added.Count == 0 && mapped.Count == stored.Columns.Count && SameShownColumns(mapped, stored) &&
            string.Equals(table.Schema, stored.Schema, StringComparison.Ordinal) && string.Equals(table.Name, stored.Name, StringComparison.Ordinal))
        {
            // Nothing was renamed, added or hidden: the retired description serves as it is.
            indexes.AddRange(retiredIndexes);
            return stored;
        }
        var columns = new SqlCatalogColumn[mapped.Count + added.Count];
        var dropped = new List<int>();
        for (int physical = 0, next = 0; physical < stored.PhysicalColumnCount; physical++)
        {
            if (next < mapped.Count && mapped[next].Physical == physical) { columns[next] = mapped[next++].Column; }
            else { dropped.Add(physical); }
        }
        added.CopyTo(columns, mapped.Count);
        string[]? key = stored.PrimaryKeyColumns.Count == 0 ? null : new string[stored.PrimaryKeyColumns.Count];
        for (int index = 0; key is not null && index < key.Length; index++)
        {
            if (names.TryGetValue(stored.PrimaryKeyColumns[index], out string? name)) { key[index] = name; }
            else { key = null; }
        }
        // Constraints govern writes, and a write through a shown description is refused.
        var shownTable = new SqlCatalogTable(owner, table.Schema, table.Name, columns, key, table.Owner, table.OwningSchema,
            droppedColumnOrdinals: dropped) { RowNumberIndex = stored.RowNumberIndex };
        var sources = new Dictionary<SqlCatalogIndex, SqlCatalogIndex>(ReferenceEqualityComparer.Instance);
        foreach (var index in retiredIndexes)
        {
            if (ShowIndex(index, names) is not { } shownIndex)
            {
                if (index.IsClustered)
                {
                    // Keep the tree as storage only. The missing key makes it ineligible
                    // for a planned seek, but its other columns still supply values.
                    shownTable.ClusteredIndex = index;
                    var ordinals = new int[index.ColumnNames.Count];
                    for (int i = 0; i < ordinals.Length; i++)
                    {
                        ordinals[i] = names.TryGetValue(index.ColumnNames[i], out var name)
                            ? ColumnOrdinal(shownTable, name) : -1;
                    }
                    shownTable.ShownClusteringOrdinals = ordinals;
                }
                continue;
            }
            if (shownIndex.IsClustered) { shownTable.ClusteredIndex = shownIndex; }
            indexes.Add(shownIndex);
            if (!ReferenceEquals(shownIndex, index)) { sources.Add(shownIndex, index); }
        }
        _shownOwners.AddOrUpdate(shownTable, new ShownOwner(sources));
        return shownTable;
    }

    // The retired owner's index under the present column names. An index on a column the
    // snapshot no longer knows is left out, and so is a partial index whose predicate names a
    // renamed column: its text names the stored columns. A plan without it scans.
    private static SqlCatalogIndex? ShowIndex(SqlCatalogIndex index, Dictionary<string, string> names)
    {
        bool renamed = false;
        foreach (string column in index.Dependencies)
        {
            if (!names.TryGetValue(column, out string? name)) { return null; }
            renamed |= !string.Equals(column, name, StringComparison.Ordinal);
        }
        if (!renamed) { return index; }
        foreach (string column in index.PredicateColumns)
        {
            if (!string.Equals(column, names[column], StringComparison.Ordinal)) { return null; }
        }
        var keys = new string[index.ColumnNames.Count];
        for (int at = 0; at < keys.Length; at++) { keys[at] = names[index.ColumnNames[at]]; }
        var included = new string[index.IncludedColumns.Count];
        for (int at = 0; at < included.Length; at++) { included[at] = names[index.IncludedColumns[at]]; }
        return new SqlCatalogIndex(index.TableObjectId, index.Name, keys, index.IsUnique, index.Owner, index.OwningSchema,
            index.IsPrimaryKey, index.Predicate, index.PredicateColumns, index.PredicateFunctionCalls, index.KeyOrders)
        {
            IncludedColumns = included,
            IsClustered = index.IsClustered,
            Posting = index.Posting,
        };
    }

    private static bool SameShownColumns(List<(int Physical, SqlCatalogColumn Column)> mapped, SqlCatalogTable stored)
    {
        for (int index = 0; index < mapped.Count; index++)
        {
            if (!ReferenceEquals(mapped[index].Column, stored.Columns[index])) { return false; }
        }
        return true;
    }

    private static bool HasShownDependency(SqlCatalogView view, Dictionary<ulong, ulong> shownIds)
    {
        for (int index = 0; index < view.TableDependencies.Count; index++)
        {
            if (shownIds.ContainsKey(view.TableDependencies[index])) { return true; }
        }
        return false;
    }

    private static Dictionary<string, string> ShownColumnKeys(SqlCatalogSnapshot basis, Dictionary<ulong, ulong> shownIds)
    {
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in basis.Tables)
        {
            if (!shownIds.TryGetValue(table.ObjectId, out ulong owner)) { continue; }
            foreach (var column in table.Columns)
            {
                keys[SqlObjectIdentity.Column(table.ObjectId, column.Name)] = SqlObjectIdentity.Column(owner, column.Name);
            }
        }
        return keys;
    }

    private static SqlCatalogTable RetiredTable(SqlCatalogSnapshot before, ulong objectId)
    {
        foreach (var table in before.Tables)
        {
            if (table.ObjectId == objectId) { return table; }
        }
        throw new InvalidOperationException(ErrorMessages.RetiredOwnerMissing);
    }

    private static string? ColumnNameAt(SqlCatalogTable table, int physical)
    {
        for (int ordinal = 0; ordinal < table.Columns.Count; ordinal++)
        {
            if (table.GetPhysicalOrdinal(ordinal) == physical) { return table.Columns[ordinal].Name; }
        }
        return null;
    }

    private static int ColumnOrdinal(SqlCatalogTable table, string? name)
    {
        for (int ordinal = 0; name is not null && ordinal < table.Columns.Count; ordinal++)
        {
            if (string.Equals(table.Columns[ordinal].Name, name, StringComparison.OrdinalIgnoreCase)) { return ordinal; }
        }
        return -1;
    }

    // The derived images made from one image, one per owner set a snapshot needed.
    private sealed class ShownImages
    {
        internal List<(ulong[] Owners, SqlCatalogSnapshot Image)> Images { get; } = new();
    }

    // The shown indexes that were renamed, each with the retired index whose tree it reads.
    private sealed class ShownOwner
    {
        internal ShownOwner(Dictionary<SqlCatalogIndex, SqlCatalogIndex> sources) { Sources = sources; }

        internal Dictionary<SqlCatalogIndex, SqlCatalogIndex> Sources { get; }
    }
}

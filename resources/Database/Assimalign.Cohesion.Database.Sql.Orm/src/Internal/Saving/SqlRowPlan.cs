using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Finds the rows to change for the entities of a save, and an order for them that the foreign keys allow.
/// </summary>
internal sealed class SqlRowPlan
{
    private SqlRowPlan()
    {
    }

    public List<SqlRowChange> Rows { get; } = [];

    /// <summary>
    /// Gets the changed rows by their stored key.
    /// </summary>
    public Dictionary<(SqlRowAction Action, int Place, EntityKey Key), SqlRowChange> Keys { get; } = [];

    /// <summary>
    /// Finds the rows and their order.
    /// </summary>
    /// <param name="changes">All entities, also those without a change.</param>
    /// <param name="pairs">The changed pairs of many-to-many relationships between entities that are not removed.</param>
    /// <returns>The rows in the order to send them.</returns>
    /// <exception cref="InvalidOperationException">Some rows wait for each other.</exception>
    public static IReadOnlyList<SqlRowChange> Create(IReadOnlyCollection<SqlEntityChange> changes,
        IReadOnlyDictionary<(SqlLink Link, SqlEntityChange Source, SqlEntityChange Target), (bool IsAdded, SqlEntityChange Owner)> pairs)
    {
        SqlRowPlan plan = new();
        // The entity that owns a row comes before its parts, and a removed part before the one that takes its place.
        foreach (SqlEntityChange change in changes.OrderBy(change => !change.Map.IsPart ? 0 : change.State == SqlEntryState.Removed ? 1 : 2))
        {
            plan.AddMainRow(change);
            foreach (SqlTable table in change.Map.SecondTables)
            {
                plan.AddSecondRow(change, table);
            }
        }

        foreach (var ((link, source, target), (isAdded, _)) in pairs)
        {
            plan.AddPair(link, source, target, isAdded);
        }

        foreach (SqlEntityChange change in changes)
        {
            plan.AddPairsOfRemoved(change);
        }

        plan.SetOrder(changes);
        return plan.Sort();
    }

    private SqlRowChange GetRow(SqlRowAction action, SqlTable table, EntityKey key, IEnumerable<(string Column, object? Value)> columns,
        string subject, bool isExpected = true)
    {
        if (!Keys.TryGetValue((action, table.Place, key), out SqlRowChange? row))
        {
            row = new SqlRowChange(action, table, columns, subject, isExpected);
            Keys.Add((action, table.Place, key), row);
            Rows.Add(row);
        }

        return row;
    }

    private SqlRowChange GetRow(SqlRowAction action, SqlTable table, SqlEntityChange change, bool isExpected = true)
        => GetRow(action, table, change.Key, table.Key.Zip(change.Map.Key, (column, slot) => (column, change.GetSent(slot))),
            change.Map.Accessor.Type.Name, isExpected);

    private void AddMainRow(SqlEntityChange change)
    {
        SqlEntityMap map = change.Map;
        IEnumerable<int> slots = Enumerable.Range(0, map.Slots.Count).Where(slot => map.Slots[slot].Table == map.Table && !map.Key.Contains(slot));
        if (change.State == SqlEntryState.Removed)
        {
            if (change.Entry.Key is not null)
            {
                // The row of a part stays when its owner stays.
                change.MainRow = !map.IsPart ? GetRow(SqlRowAction.Delete, map.Table, change)
                    : Keys.GetValueOrDefault((SqlRowAction.Delete, map.Table.Place, change.Key)) ?? GetRow(SqlRowAction.Update, map.Table, change);
                foreach (int slot in slots)
                {
                    change.MainRow.Values[map.Slots[slot].Column] = null;
                }
            }

            return;
        }

        // A part joins the row of its owner when both are new.
        change.MainRow = map.IsPart ? Keys.GetValueOrDefault((SqlRowAction.Insert, map.Table.Place, change.Key))
            : change.State == SqlEntryState.Added ? GetRow(SqlRowAction.Insert, map.Table, change) : null;
        int[] written = [.. change.MainRow is null ? slots.Intersect(change.Written) : slots];
        if (written.Length > 0)
        {
            change.MainRow ??= GetRow(SqlRowAction.Update, map.Table, change);
            foreach (int slot in written)
            {
                change.MainRow.Values[map.Slots[slot].Column] = change.GetSent(slot);
            }
        }
    }

    // A second table has a row only for an entity with a value in it.
    private void AddSecondRow(SqlEntityChange change, SqlTable table)
    {
        SqlEntityMap map = change.Map;
        int[] slots = [.. Enumerable.Range(0, map.Slots.Count).Where(slot => map.Slots[slot].Table == table)];
        int[] written = [.. slots.Intersect(change.Written)];
        if (change.State == SqlEntryState.Removed ? change.Entry.Key is null : written.Length == 0)
        {
            return;
        }

        bool isLoaded = change.State == SqlEntryState.Loaded;
        bool hasValue = change.State != SqlEntryState.Removed && (isLoaded ? slots : written).Any(slot => change.Row[slot] is not null);
        bool hadValue = isLoaded && slots.Any(slot => change.Entry.Row![slot] is not null);
        SqlRowAction? action = change.State switch
        {
            SqlEntryState.Added => hasValue ? SqlRowAction.Insert : null,
            _ when hasValue => hadValue ? SqlRowAction.Update : SqlRowAction.Merge,
            // Other values can be stored that an entity noted for an update does not have.
            SqlEntryState.Updated when written.Length < slots.Length => SqlRowAction.Update,
            _ => SqlRowAction.Delete
        };
        if (action is { } kind)
        {
            SqlRowChange row = GetRow(kind, table, change, isExpected: hasValue);
            foreach (int slot in kind == SqlRowAction.Delete ? [] : written)
            {
                row.Values[map.Slots[slot].Column] = change.GetSent(slot);
            }

            if (kind == SqlRowAction.Delete)
            {
                row.Precede(change.MainRow);
            }
            else
            {
                change.MainRow?.Precede(row);
            }
        }
    }

    private void AddPair(SqlLink link, SqlEntityChange source, SqlEntityChange target, bool isAdded)
    {
        SqlRowChange row = GetRow(isAdded ? SqlRowAction.Insert : SqlRowAction.Delete, link.Join!, new EntityKey([.. source.Key.Parts, .. target.Key.Parts]),
            GetColumns(link, source).Concat(GetColumns(link.Inverse, target)), link.ToString(), isExpected: isAdded);
        foreach (SqlEntityChange end in isAdded ? [source, target] : Array.Empty<SqlEntityChange>())
        {
            Keys.GetValueOrDefault((SqlRowAction.Insert, end.Map.Table.Place, end.Key))?.Precede(row);
        }
    }

    // The entity can have pairs that were never loaded, and a list of the other entity can have them.
    private void AddPairsOfRemoved(SqlEntityChange change)
    {
        if (change.State == SqlEntryState.Removed && change.Entry.Key is not null)
        {
            foreach (SqlLink link in change.Map.Links.Where(link => link.Join is not null))
            {
                SqlRowChange row = new(SqlRowAction.Delete, link.Join!, GetColumns(link, change), link.ToString(), isExpected: false);
                Rows.Add(row);
                row.Precede(change.MainRow);
            }
        }
    }

    private static IEnumerable<(string Column, object? Value)> GetColumns(SqlLink link, SqlEntityChange source)
        => link.SourceColumns.Zip(link.SourceSlots, (column, slot) => (column, source.GetSent(slot)));

    private void SetOrder(IReadOnlyCollection<SqlEntityChange> changes)
    {
        Dictionary<(SqlLink, EntityKey), SqlRowChange> freed = [];
        var foreignKeys = changes.Where(change => change.MainRow is not null)
            .SelectMany(change => change.Map.Links.Where(link => link.IsOnSource).Select(link => (Change: change, Link: link, Slot: link.SourceSlots[0])))
            .Where(key => key.Change.State == SqlEntryState.Removed || key.Change.Written.Contains(key.Slot)).ToArray();
        foreach (var (change, link, slot) in foreignKeys)
        {
            // The stored value of an entity that was not loaded is only known from its property.
            object? stored = change.State == SqlEntryState.Removed && change.Entry.Row is null ? change.Row[slot] : change.GetStored(slot);
            if (stored is not null)
            {
                EntityKey key = new(stored);
                change.MainRow!.Precede(Keys.GetValueOrDefault((SqlRowAction.Delete, link.Target.Table.Place, key)));
                freed.TryAdd((link, key), change.MainRow!);
            }
        }

        foreach (var (change, link, slot) in foreignKeys.Where(key => key.Change.State != SqlEntryState.Removed))
        {
            if (change.Row[slot] is { } value)
            {
                EntityKey key = new(value);
                Keys.GetValueOrDefault((SqlRowAction.Insert, link.Target.Table.Place, key))?.Precede(change.MainRow);
                if (!link.Inverse.IsCollection)
                {
                    // Only one row can have this foreign key.
                    freed.GetValueOrDefault((link, key))?.Precede(change.MainRow);
                }
            }
        }

        foreach (var ((_, place, key), row) in Keys.Where(row => row.Key.Action == SqlRowAction.Insert))
        {
            Keys.GetValueOrDefault((SqlRowAction.Delete, place, key))?.Precede(row);
        }
    }

    private List<SqlRowChange> Sort()
    {
        List<SqlRowChange> sorted = new(Rows.Count);
        PriorityQueue<SqlRowChange, (int Action, int Place, int Number)> ready = new();
        int number = 0;
        Rows.ForEach(Enqueue);
        while (ready.TryDequeue(out SqlRowChange? row, out _))
        {
            sorted.Add(row);
            foreach (SqlRowChange follower in row.Followers)
            {
                follower.Waiting--;
                Enqueue(follower);
            }
        }

        return sorted.Count == Rows.Count ? sorted : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.SaveCircular, string.Join(", ", Rows.Where(row => row.Waiting > 0).Select(row => row.Subject).Distinct())));

        void Enqueue(SqlRowChange row)
        {
            if (row.Waiting == 0)
            {
                ready.Enqueue(row, ((int)row.Action, row.Action == SqlRowAction.Delete ? -row.Table.Place : row.Table.Place, number++));
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm.Internal;

/// <summary>
/// Describes what a save does with one document.
/// </summary>
/// <param name="Map">The class of the entity.</param>
/// <param name="Action">
/// What happens to the stored document, such as <c>UPDATE SET t."age" = s[1]</c>, or <see langword="null"/> for a new one.
/// </param>
/// <param name="Values">The id, followed by the values in the action or by the new document.</param>
internal sealed record DocumentRow(EntityMap Map, string? Action, object?[] Values)
{
    /// <summary>
    /// Gets where <see cref="Values"/> has the version that the document has to have, if there is one.
    /// </summary>
    public int? Version { get; private init; }

    /// <summary>
    /// Finds what a save does with the document of an entity.
    /// </summary>
    /// <param name="change">The change of the entity.</param>
    /// <param name="pairs">The changed many-to-many relationships for which the document has the ids.</param>
    /// <returns>The row, or <see langword="null"/> when the document stays as it is.</returns>
    public static DocumentRow? Create(EntityChange change, IEnumerable<(EntityLink Link, EntityChange Related, bool IsAdded)> pairs)
    {
        // A property for the ids is written like any other.
        var ids = pairs.Where(pair => !change.HasKeys(pair.Link)).ToLookup(pair => pair.Link);
        DocumentRow? row = change.State switch
        {
            EntityState.Removed => change.Entry.Key is null ? null : new DocumentRow(change.Map, "DELETE", [change.Id]),
            EntityState.Added => new DocumentRow(change.Map, Action: null, [change.Id, CreateDocument(change, ids)]),
            _ => CreateUpdate(change, ids)
        };
        return row is not null && change.Map.Version is { } version && (change.State == EntityState.Removed || change.Written.Contains(version))
            && change.State != EntityState.Added
            ? row with { Values = [.. row.Values, change.Map.Slots[version].Mapping.ToSent(change.ExpectedVersion)], Version = row.Values.Length } : row;
    }

    /// <summary>
    /// Frees the one-to-one references that another document takes over in the same save. A unique index allows no two at any
    /// time.
    /// </summary>
    /// <param name="changes">The changes of all entities.</param>
    /// <returns>The rows, which can also be those of <see cref="Create"/>.</returns>
    public static IEnumerable<DocumentRow> CreateReleases(IEnumerable<EntityChange> changes)
    {
        var references = changes.Where(change => change.State != EntityState.Removed).SelectMany(change => change.Map.Links
            .Where(link => link.IsOnSource && !link.Inverse.IsCollection && change.Written.Contains(link.SourceSlots[0]))
            .Select(link => (Change: change, link.Navigation, Slot: link.SourceSlots[0]))).ToArray();
        var taken = references.Select(reference => (reference.Navigation, Value: reference.Change.Row[reference.Slot])).ToHashSet();
        return references.Where(reference => reference.Change.GetStored(reference.Slot) is { } stored && taken.Contains((reference.Navigation, stored)))
            .Select(reference => new DocumentRow(reference.Change.Map, $"UPDATE SET t{reference.Change.Map.Slots[reference.Slot].Access} = MISSING", [reference.Change.Id]));
    }

    private static Dictionary<string, object?> CreateDocument(EntityChange change, ILookup<EntityLink, (EntityLink, EntityChange Related, bool)> ids)
    {
        var fields = GetFields(change, "").Concat(ids.Select(link => (link.Key.Field, (object?)link.Select(pair => pair.Related.Id).ToArray<object?>())));
        return CreateObject(change.Map.Kind is not { } kind || change.Map.Slots.Contains(kind.Slot) ? fields
            : fields.Append((kind.Slot.Field, kind.Slot.Mapping.ToSent(kind.Value))));
    }

    private static DocumentRow? CreateUpdate(EntityChange change, ILookup<EntityLink, (EntityLink, EntityChange Related, bool IsAdded)> ids)
    {
        List<object?> values = [change.Id];
        List<string> sets = [];
        foreach (var (slot, field) in change.Written.Select(slot => (slot, Field: GetTarget(change, slot))).DistinctBy(target => target.Field))
        {
            object? value = change.Map.Slots[slot].Field == field ? change.GetSent(slot)
                : CreateObject(GetFields(change, field + ".")) is { Count: > 0 } fields ? fields : null;
            sets.Add($"t{EntitySlot.GetAccess(field)} = {(value is null ? "MISSING" : AddValue(value))}");
        }

        foreach (var link in ids)
        {
            // Another context can have changed the same array, so this changes only what is known here.
            string field = $"t{EntitySlot.GetAccess(link.Key.Field)}";
            string stored = $"IFMISSINGORNULL({field}, [])";
            string dropped = AddValue(link.Where(pair => !pair.IsAdded).Select(pair => pair.Related.Id).ToArray<object?>());
            string added = AddValue(link.Where(pair => pair.IsAdded).Select(pair => pair.Related.Id).ToArray<object?>());
            sets.Add($"{field} = (SELECT RAW x FROM {stored} AS x WHERE x NOT IN {dropped} UNION ALL SELECT RAW y FROM {added} AS y WHERE y NOT IN {stored})");
        }

        return sets.Count == 0 ? null : new DocumentRow(change.Map, $"UPDATE SET {string.Join(", ", sets)}", [.. values]);

        string AddValue(object value)
        {
            values.Add(value);
            return $"s[{values.Count - 1}]";
        }
    }

    // An object that gets its first value or loses its last one is written as a whole. The document can have null in its place,
    // which cannot get a field, and it should not keep an empty object. For an entity that was not loaded, nothing is known
    // about what the document has.
    private static string GetTarget(EntityChange change, int slot)
    {
        EntityMap map = change.Map;
        string field = map.Slots[slot].Field;
        for (int end = field.IndexOf('.'); end >= 0; end = field.IndexOf('.', end + 1))
        {
            string prefix = field[..(end + 1)];
            int[] inside = [.. map.Slots.Index().Where(other => other.Item.Field.StartsWith(prefix, StringComparison.Ordinal)).Select(other => other.Index)];
            // The object can also have fields without a property.
            if (map.Collection.Fields.Count(other => other.Name.StartsWith(prefix, StringComparison.Ordinal)) == inside.Length
                && (change.State == EntityState.Updated ? inside.All(change.Written.Contains)
                    : inside.All(other => change.GetStored(other) is null) || inside.All(other => change.Row[other] is null)))
            {
                return field[..end];
            }
        }

        return field;
    }

    private static IEnumerable<(string Field, object? Value)> GetFields(EntityChange change, string prefix)
        => change.Map.Slots.Index().Where(slot => slot.Item.Field.StartsWith(prefix, StringComparison.Ordinal))
            .Select(slot => (slot.Item.Field[prefix.Length..], change.GetSent(slot.Index)));

    // A document has no field without a value.
    private static Dictionary<string, object?> CreateObject(IEnumerable<(string Field, object? Value)> fields)
        => fields.Where(field => field.Value is not null).Select(field => (Names: field.Field.Split('.', 2), field.Value)).GroupBy(field => field.Names[0])
            .ToDictionary(field => field.Key, field => field.First() is { Names: [_], Value: var value } ? value
                : CreateObject(field.Select(inner => (inner.Names[1], inner.Value))));
}

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

/// <summary>
/// Describes what a save does with one entry. A new entity can take the place of a removed one.
/// </summary>
/// <param name="Key">The key of the entry.</param>
/// <param name="Removed">The entity that leaves the entry, or <see langword="null"/>.</param>
/// <param name="Written">The entity that the entry has after the save, or <see langword="null"/> when it is deleted.</param>
internal sealed record EntryWrite(string Key, EntityChange? Removed, EntityChange? Written)
{
    public EntityMap Map => (Written ?? Removed)!.Map;

    /// <summary>
    /// Gets the entity that the database has, or <see langword="null"/> when the key has to be free.
    /// </summary>
    public EntityEntry? Current => (Removed ?? (Written!.State == EntityState.Added ? null : Written))?.Entry;

    /// <summary>
    /// Gets whether the entry has another version than the entity was read with.
    /// </summary>
    public bool IsOutdated => (Removed ?? Written) is { Map: { Version: { } version } map, State: not EntityState.Added } change
        && !StoredType.AreEqual(map.Read(change.Key, change.Entry.Stored!.Value)[version], change.ExpectedVersion);

    /// <summary>
    /// Gets the key of the entry that this one is under.
    /// </summary>
    public string? Parent => field ??= Map.Parent?.Target.WriteKey(Map.GetParentKey((Written ?? Removed)!.Key));

    /// <summary>
    /// Finds the entries that a save changes.
    /// </summary>
    /// <param name="changes">The changes of all entities.</param>
    /// <returns>The entries, each of them once.</returns>
    /// <exception cref="SaveException">Two entities have the same key.</exception>
    public static IReadOnlyList<EntryWrite> Create(IEnumerable<EntityChange> changes) => [.. changes
        .Where(change => change.State == EntityState.Removed ? change.Entry.Key is not null : change.State == EntityState.Added || change.Written.Count > 0)
        .GroupBy(change => change.Map.WriteKey(change.Key), (key, changes) => changes.ToLookup(change => change.State == EntityState.Removed) switch
        {
            var same when same[true].Take(2).Count() < 2 && same[false].Take(2).Count() < 2 => new EntryWrite(key, same[true].FirstOrDefault(), same[false].FirstOrDefault()),
            // Two prefixes can lead to one key, such as files/{bucket}/{path} and files/{id}/settings.
            var same => throw SaveException.Create(OrmErrorCode.AlreadyExists, ErrorMessages.EntityAlreadyExists, same.Last().Last().Map)
        })];

    /// <summary>
    /// Creates what the client sends. The database does it only when it still has the entry that this context saw last.
    /// </summary>
    /// <returns>The write.</returns>
    public KeyValueWrite CreateRequest()
    {
        long? etag = Current?.Stored?.ETag;
        return Written is null ? KeyValueWrite.Delete(KeyText.Encode(Key), etag)
            : KeyValueWrite.Put(KeyText.Encode(Key), JsonText.Write(GetProperties(Written)), etag is { } known ? KeyValueWriteCondition.IfETagMatches(known) : KeyValueWriteCondition.IfAbsent);
    }

    // An entry keeps what the class has no property for, and has no property without a value.
    private static OrderedDictionary<string, object?> GetProperties(EntityChange change)
    {
        OrderedDictionary<string, object?> properties = [];
        foreach (JsonProperty property in change.State == EntityState.Added ? default : change.Map.ReadObject(change.Entry.Stored!.Value).EnumerateObject())
        {
            properties[property.Name] = property.Value;
        }

        foreach (int slot in change.Written)
        {
            if (change.Map.Slots[slot].Property is not { } name)
            {
                continue;
            }

            if (change.GetSent(slot) is { } value)
            {
                properties[name] = value;
            }
            else
            {
                properties.Remove(name);
            }
        }

        return properties;
    }
}

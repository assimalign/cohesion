using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class SavePlan
{
    /// <summary>
    /// Gets the statements in the order to send them.
    /// </summary>
    public IReadOnlyList<DocumentSaveStatement> Statements => field ??= DocumentSaveStatement.Create(this);

    // A property can have the keys of a many-to-many relationship. Then a change of the property changes the lists on both
    // sides, and a change of a list changes the property.
    partial void Complete()
    {
        EntityChange[] saved = [.. Changes.Values.Where(change => change.State != EntityState.Removed)];
        var owners = saved.SelectMany(change => change.Map.Links.Where(link => link.IsPair && link.IsDeclared && change.HasKeys(link))
            .Select(link => (Change: change, Link: link))).ToArray();
        if (owners.Length == 0)
        {
            return;
        }

        var pairs = Pairs.ToLookup(pair => (pair.Key.Source, pair.Key.Link), pair => (Related: pair.Key.Target, pair.Value.IsAdded));
        var known = saved.ToLookup(change => (change.Map.Root, change.Key));
        foreach (var (change, link) in owners)
        {
            change.SetKeys(link,
                added: pairs[(change, link)].Where(pair => pair.IsAdded && pair.Related.State != EntityState.Removed).Select(pair => pair.Related.Key),
                dropped: pairs[(change, link)].Where(pair => !pair.IsAdded).Select(pair => pair.Related.Key));
            // Nothing is known about what is stored for an entity that was not loaded.
            IReadOnlyList<EntityKey> stored = EntityChange.GetKeys(link, change.State == EntityState.Loaded ? change.Entry.Row![link.FieldSlot] : null);
            IReadOnlyList<EntityKey> current = EntityChange.GetKeys(link, change.Row[link.FieldSlot]);
            foreach (var (key, isAdded) in current.Except(stored).Select(key => (key, true)).Concat(stored.Except(current).Select(key => (key, false))))
            {
                foreach (EntityChange related in known[(link.Target.Root, key)])
                {
                    Pairs.TryAdd((link, change, related), (isAdded, change));
                }
            }
        }
    }
}

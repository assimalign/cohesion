using System;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityMap
{
    /// <summary>
    /// Finds a relationship by the name of its property.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns>The relationship, or <see langword="null"/> when no property of this name leads to another entity.</returns>
    public EntityLink? FindLink(string name) => Links.FirstOrDefault(link => link.Index >= 0 && link.Navigation.Name == name);

    /// <summary>
    /// Finds a stored value by the path of its property.
    /// </summary>
    /// <param name="path">The path, such as <c>Info.Surname</c>.</param>
    /// <returns>Its index, or <see langword="null"/> when the path leads to something else.</returns>
    public int? FindValue(string path)
        => Enumerable.Range(0, Accessor.Values.Count).Where(slot => Slots[slot].Path == path).Select(slot => (int?)slot).FirstOrDefault();

    /// <summary>
    /// Gets the stored values of a value object.
    /// </summary>
    /// <param name="path">The path of the value object.</param>
    /// <returns>Their indexes, or none when the path leads to something else.</returns>
    public IEnumerable<int> GetValues(string path)
        => Enumerable.Range(0, Accessor.Values.Count).Where(slot => Slots[slot].Path.StartsWith(path + ".", StringComparison.Ordinal));

    /// <summary>
    /// Converts a key to what the database compares.
    /// </summary>
    /// <param name="key">The stored key.</param>
    /// <returns>The values that the client sends for it.</returns>
    public partial IReadOnlyList<object?> GetSentKey(EntityKey key);
}

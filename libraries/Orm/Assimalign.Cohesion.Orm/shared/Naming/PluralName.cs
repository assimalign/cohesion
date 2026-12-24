using System;

// Deviates from the repo RootNamespace rule per design decision: this stateless helper is linked into the Orm packages
// whose convention names a place with a plural, so that they form one the same way.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Forms the default name of a place that holds many entities.
/// </summary>
internal static class PluralName
{
    /// <summary>
    /// Gets the regular English plural of an entity name, so <c>Person</c> becomes <c>Persons</c>. A name that ends in a single
    /// <c>s</c>, such as <c>Settings</c>, is taken as a plural.
    /// </summary>
    /// <param name="name">The entity name without its suffix.</param>
    /// <returns>The regular plural, or the supplied name when already plural.</returns>
    public static string Get(string name) => name switch
    {
        [.., 's', 's'] or [.., 'x'] or [.., 'z'] or [.., 'c', 'h'] or [.., 's', 'h'] => name + "es",
        [.., 's'] => name,
        [.., not ('a' or 'e' or 'i' or 'o' or 'u'), 'y'] => string.Concat(name.AsSpan(0, name.Length - 1), "ies"),
        _ => name + "s"
    };
}

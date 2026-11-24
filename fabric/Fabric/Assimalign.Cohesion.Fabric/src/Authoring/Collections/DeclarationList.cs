using System;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Carries a snapshot of the items assigned to a declaration list.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DeclarationList
{
    /// <summary>
    /// Copies items from a collection expression into a declaration list.
    /// </summary>
    /// <typeparam name="T">The type of value carried by the declaration.</typeparam>
    /// <param name="items">The entries supplied by the collection expression.</param>
    /// <returns>The declaration collection.</returns>
    /// <remarks>Used by the compiler to materialize declaration list expressions.</remarks>
    public static DeclarationList<T> Create<T>(ReadOnlySpan<T> items) => new(items.ToArray());
}

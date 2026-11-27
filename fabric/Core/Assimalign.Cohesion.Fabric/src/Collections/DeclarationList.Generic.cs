using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Carries a snapshot of the items assigned to a declaration list.
/// </summary>
/// <typeparam name="T">The type of value carried by the declaration.</typeparam>
[CollectionBuilder(typeof(DeclarationListFactory), nameof(DeclarationListFactory.Create))]
// Deviates from the repo interface-first rule per design decision: the concrete list controls collection-expression binding and initializer diagnostics.
public sealed class DeclarationList<T> : IEnumerable<T>
{
    internal DeclarationList(T[] items)
    {
        Items = items;
    }

    /// <summary>
    /// Provides the compiler diagnostic for constructing a declaration list with new().
    /// </summary>
    [Obsolete(DeclarationObsoleteMessages.ListNew, true)]
    public DeclarationList()
    {
        Items = [];
    }

    internal T[] Items { get; }

    /// <summary>
    /// Provides the compiler diagnostic for adding items through a collection initializer.
    /// </summary>
    /// <param name="item">The item offered to the collection initializer.</param>
    [Obsolete(DeclarationObsoleteMessages.ListNew, true)]
    public void Add(T item)
    {
    }

    /// <summary>
    /// Provides the compiler diagnostic for assigning a kept collection directly.
    /// </summary>
    /// <param name="kept">The collection held by the caller.</param>
    /// <returns>A copy of the collection.</returns>
    [Obsolete(DeclarationObsoleteMessages.ListKept, true)]
    public static implicit operator DeclarationList<T>(List<T> kept) => new([.. kept]);

    /// <summary>
    /// Provides the compiler diagnostic for assigning a kept collection directly.
    /// </summary>
    /// <param name="kept">The collection held by the caller.</param>
    /// <returns>A copy of the collection.</returns>
    [Obsolete(DeclarationObsoleteMessages.ListKept, true)]
    public static implicit operator DeclarationList<T>(T[] kept) => new([.. kept]);

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => Items.GetEnumerator();
}

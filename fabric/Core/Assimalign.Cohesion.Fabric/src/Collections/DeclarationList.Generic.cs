using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Carries a snapshot of the items assigned to a declaration list.
/// </summary>
/// <typeparam name="T">The type of value carried by the declaration.</typeparam>
[CollectionBuilder(typeof(DeclarationListFactory), nameof(DeclarationListFactory.Create))]
// Deviates from the repo interface-first rule per design decision: the concrete list controls collection-expression binding.
public sealed class DeclarationList<T> : IEnumerable<T>
{
    internal DeclarationList(T[] items)
    {
        Items = items;
    }

    internal T[] Items { get; }

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => Items.GetEnumerator();
}

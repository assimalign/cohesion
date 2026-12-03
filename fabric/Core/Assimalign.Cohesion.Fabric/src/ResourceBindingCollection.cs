using System;
using System.Collections;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Stores the bindings attached to a resource declaration.</summary>
public sealed class ResourceBindingCollection : IResourceBindingCollection
{
    private readonly List<IResourceBinding> _bindings = [];

    /// <summary>Attaches a binding to the resource.</summary>
    /// <param name="binding">The binding to apply when building the manifest.</param>
    public void Add(IResourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        _bindings.Add(binding);
    }

    /// <inheritdoc />
    public IEnumerator<IResourceBinding> GetEnumerator() => _bindings.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

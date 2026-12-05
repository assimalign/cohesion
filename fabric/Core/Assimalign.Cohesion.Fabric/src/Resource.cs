using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides identity and binding registration for a typed resource.
/// </summary>
public abstract class Resource : IBindableResource
{
    private readonly List<IResourceBinding> _bindings = [];

    /// <summary>
    /// Initializes a resource.
    /// </summary>
    protected Resource()
    {
        Bindings = _bindings.AsReadOnly();
    }

    /// <inheritdoc />
    public virtual ResourceId Id => new(Name, Category);

    /// <inheritdoc />
    public abstract ResourceName Name { get; }

    /// <inheritdoc />
    public abstract ResourceCategory Category { get; }

    /// <inheritdoc />
    public IReadOnlyList<IResourceBinding> Bindings { get; }

    IResourceProperties? IResource.Properties => null;

    /// <inheritdoc />
    public void Bind(IResourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        OnBind(binding);
        _bindings.Add(binding);
    }

    /// <summary>
    /// Runs before a binding is added to this resource.
    /// </summary>
    /// <param name="binding">The binding being added.</param>
    protected virtual void OnBind(IResourceBinding binding) { }
}

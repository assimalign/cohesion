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

    /// <summary>
    /// Gets or sets whether a remote change may replace this resource's properties. The default is
    /// <see langword="true"/>. What can change is limited to what the resource's definition lists.
    /// </summary>
    public bool AllowStateChange { get; set; } = true;

    internal virtual Resource Detach() => (Resource)MemberwiseClone();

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

    /// <summary>
    /// Creates the definition that registers this resource in a built model.
    /// </summary>
    /// <param name="dependsOn">The IDs of resources in the same model that must be applied first.</param>
    /// <returns>A definition that wraps this resource.</returns>
    /// <remarks>
    /// The model build calls this once per build, after the resource's prerequisites are final. A package
    /// overrides it to return its own definition type. The returned definition must wrap this resource.
    /// </remarks>
    protected internal virtual ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn) => new(this, dependsOn);
}

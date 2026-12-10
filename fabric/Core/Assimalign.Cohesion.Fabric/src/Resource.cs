using System;
using System.Collections.Generic;


namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides identity and binding registration for a typed resource.
/// </summary>
public abstract class Resource
{
    private readonly List<ResourceBinding> _bindings;
    private Dictionary<string, string> _metadata;

    /// <summary>
    /// Initializes a resource.
    /// </summary>
    protected Resource(ResourceName name, ResourceCategory category)
    {
        _bindings = [];
        _metadata = new(StringComparer.Ordinal);

        Id = new(name, category);
        Name = name;
    }

    protected Resource(ResourceName name, ResourceCategory category, ResourceProperties properties)
        : this(name, category)
    {
        Properties = properties;
    }

    /// <summary>
    /// Gets the resource identifier.
    /// </summary>
    public ResourceId Id { get; }

    /// <summary>
    /// Gets the name of the resource.
    /// </summary>
    public ResourceName Name { get; }

    /// <summary>
    /// Gets the desired properties, if the resource has properties.
    /// </summary>
    public virtual ResourceProperties? Properties { get; protected set; }

    /// <summary>
    /// Gets the resource's case-sensitive metadata.
    /// </summary>
    public Dictionary<string, string> Metadata => _metadata;

    /// <summary>
    /// Gets the bindings of the resource.
    /// </summary>
    public IReadOnlyList<ResourceBinding> Bindings => _bindings.AsReadOnly();

    /// <summary>
    /// Copies the resource for a desired-state transformation, keeping its identity and bindings.
    /// </summary>
    /// <returns>A copy with its own metadata dictionary.</returns>
    protected Resource Detach() => DetachCore();

    /// <summary>
    /// Copies the resource and its properties while preserving identity and bindings.
    /// </summary>
    public Resource Copy() => DetachCore();

    internal virtual Resource DetachCore()
    {
        var copy = (Resource)MemberwiseClone();
        copy._metadata = new Dictionary<string, string>(_metadata, StringComparer.Ordinal);
        return copy;
    }

    /// <inheritdoc />
    public void Bind(ResourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        OnBind(binding);
        _bindings.Add(binding);
    }

    internal void BindDeserialized(ResourceBinding binding) => _bindings.Add(binding);

    /// <summary>
    /// Runs before a binding is added to this resource.
    /// </summary>
    /// <param name="binding">The binding being added.</param>
    protected virtual void OnBind(ResourceBinding binding) { }

    /// <summary>
    /// Gets whether refreshing derived properties requires the owning application's ID.
    /// </summary>
    protected virtual bool RequiresApplicationForDerivedState => false;

    /// <summary>
    /// Refreshes derived state from the current declared properties and address.
    /// </summary>
    public void RefreshProperties(ResourceAddress address)
    {
        if (RequiresApplicationForDerivedState && address.Application.Value is null)
        {
            throw new ArgumentException(ErrorMessages.ModelPropertiesApplicationRequired, nameof(address));
        }
        OnPropertiesUpdated(address);
    }

    /// <summary>
    /// Updates derived state after properties are read or replaced.
    /// </summary>
    /// <param name="address">The resource's address.</param>
    protected virtual void OnPropertiesUpdated(ResourceAddress address) { }

    /// <summary>
    /// Creates the resource's definition with the supplied prerequisites.
    /// </summary>
    public ResourceDefinition Define(IReadOnlyList<ResourceId> dependsOn) => CreateDefinition(dependsOn);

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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides identity and binding registration for a typed resource.
/// </summary>
public abstract class Resource
{
    private List<ResourceBinding> _bindings;
    private List<ResourceId> _declaredDependencies = [];
    private IReadOnlyList<ResourceId> _dependsOn;

    /// <summary>
    /// Initializes a resource.
    /// </summary>
    protected Resource(ResourceName name, ResourceCategory category)
    {
        _bindings = [];
        _dependsOn = _declaredDependencies.AsReadOnly();

        Id = new(name, category);
        Name = name;
        Metadata = new();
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
    public virtual ResourceMetadata Metadata { get; private set; }

    /// <summary>
    /// Gets the bindings of the resource.
    /// </summary>
    public IReadOnlyList<ResourceBinding> Bindings => _bindings.AsReadOnly();

    /// <summary>
    /// Gets the IDs of resources in this manifest that must be applied first.
    /// </summary>
    public virtual IReadOnlyList<ResourceId> DependsOn => _dependsOn;

    /// <summary>
    /// Validates this resource and adds diagnostics to the supplied context.
    /// </summary>
    /// <param name="context">The validation context.</param>
    /// <param name="cancellationToken">A token that cancels validation.</param>
    /// <returns>A task that completes when validation finishes.</returns>
    public virtual ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
    {
        return ValueTask.CompletedTask;
    }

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
        copy.Metadata = new ResourceMetadata(Metadata);
        copy._bindings = [.. _bindings];
        copy._declaredDependencies = [.. _declaredDependencies];
        copy._dependsOn = Array.AsReadOnly<ResourceId>([.. DependsOn]);
        return copy;
    }

    /// <inheritdoc />
    public void Bind(ResourceBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        OnBind(binding);
        BindDeserialized(binding);
    }

    internal void BindDeserialized(ResourceBinding binding)
    {
        _bindings.Add(binding);
        if (binding.Order == ResourceBindingOrder.ReferenceFirst)
        {
            AddDependency(binding.Reference);
        }
    }

    internal void AddDependency(ResourceId prerequisite)
    {
        if (!_declaredDependencies.Contains(prerequisite))
        {
            _declaredDependencies.Add(prerequisite);
        }
        if (!_dependsOn.Contains(prerequisite))
        {
            _dependsOn = Array.AsReadOnly<ResourceId>([.. _dependsOn, prerequisite]);
        }
    }

    internal void SetBuildDependencies(IEnumerable<ResourceId> prerequisites)
    {
        _dependsOn = Array.AsReadOnly<ResourceId>([.. prerequisites.Concat(_declaredDependencies).Distinct()]);
    }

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
        if (RequiresApplicationForDerivedState && !address.Scope.IsApplication(out _))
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
}

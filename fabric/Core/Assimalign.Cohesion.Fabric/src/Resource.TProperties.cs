using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A resource with typed desired properties.
/// </summary>
/// <typeparam name="TProperties">The type of the resource properties.</typeparam>
public abstract class Resource<TProperties> : Resource
    where TProperties : ResourceProperties
{
    protected Resource(ResourceName name, ResourceCategory category)
        : base(name, category)
    {
    }

    protected Resource(ResourceName name, ResourceCategory category, TProperties properties)
        : base(name, category, properties)
    {
    }

    /// <summary>
    /// Gets or sets the resource's desired properties.
    /// </summary>
    /// <exception cref="InvalidOperationException">The properties have yet to be assigned.</exception>
    /// <exception cref="ArgumentNullException">The assigned value is <see langword="null"/>.</exception>
    public virtual new TProperties? Properties
    {
        get => (TProperties?)base.Properties;
        set => base.Properties = value;
    }

    internal override Resource DetachCore()
    {
        var copy = (Resource<TProperties>)base.DetachCore();
        copy.Properties = (TProperties?)Properties?.Detach();
        return copy;
    }

    /// <summary>
    /// Runs a callback against the resource's desired properties.
    /// </summary>
    /// <param name="configure">The callback that sets the properties.</param>
    /// <exception cref="InvalidOperationException">The properties have yet to be assigned.</exception>
    public virtual void Configure(Action<TProperties> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Properties ?? throw new InvalidOperationException(ErrorMessages.ResourcePropertiesMissing));
    }
}

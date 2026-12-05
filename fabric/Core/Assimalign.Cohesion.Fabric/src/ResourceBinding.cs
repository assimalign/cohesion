using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Contributes a resource and specifies its deployment order relative to the owner.
/// </summary>
public abstract class ResourceBinding : IResourceBinding
{
    protected ResourceBinding(IResource reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        Reference = reference;
    }

    public virtual IResource Reference { get; }

    /// <inheritdoc />
    public virtual ResourceBindingOrder Order => ResourceBindingOrder.ReferenceFirst;

    /// <summary>
    /// Creates a binding to a resource that needs no additional configuration.
    /// </summary>
    public static ResourceBinding Create(IResource reference) => new Internal.DefaultResourceBinding(reference);

    void IResourceBinding.Configure(IResourceModelContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Configure(context);
    }


    /// <summary>
    /// Configures the referenced resource and records any prerequisites it requires.
    /// </summary>
    protected virtual void Configure(IResourceModelContext context) { }
}
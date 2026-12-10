using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Contributes a resource and specifies its deployment order relative to the owner.
/// </summary>
public abstract class ResourceBinding
{
    /// <summary>
    /// Creates a binding that contributes the given resource.
    /// </summary>
    /// <param name="reference">The resource the binding contributes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="reference"/> is <see langword="null"/>.</exception>
    protected ResourceBinding(Resource reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        Reference = reference;
    }

    /// <summary>
    /// Gets the resource contributed by the binding.
    /// </summary>
    public Resource Reference { get; }

    /// <summary>
    /// Gets the deployment order of the owner and the referenced resource.
    /// </summary>
    public virtual ResourceBindingOrder Order => ResourceBindingOrder.ReferenceFirst;

    /// <summary>
    /// Configures the referenced resource and records any prerequisites it requires.
    /// </summary>
    /// <param name="context">The context of the model build that runs the binding.</param>
    public virtual void Configure(ResourceModelContext context) { }


    /// <summary>
    /// Creates a binding to a resource that needs no additional configuration.
    /// </summary>
    /// <param name="reference">The resource the binding contributes.</param>
    /// <returns>A binding that deploys the resource before its owner.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reference"/> is <see langword="null"/>.</exception>
    public static ResourceBinding Create(Resource reference) => new Internal.DefaultResourceBinding(reference);
}
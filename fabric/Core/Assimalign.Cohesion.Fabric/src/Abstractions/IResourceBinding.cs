namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Contributes a typed resource and specifies its deployment order relative to the owner.
/// </summary>
public interface IResourceBinding
{
    /// <summary>
    /// Gets the resource contributed by the binding.
    /// </summary>
    IResource Reference { get; }

    /// <summary>
    /// Gets the deployment order of the owner and the referenced resource.
    /// </summary>
    ResourceBindingOrder Order => ResourceBindingOrder.ReferenceFirst;

    /// <summary>
    /// Configures the referenced resource and records its prerequisites.
    /// </summary>
    /// <param name="context">The context of the model build that runs the binding.</param>
    void Configure(IResourceModelContext context);
}

using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A typed reference to a resource declared in the same application.
/// </summary>
/// <remarks>
/// The reference carries only the resource ID. The resource itself is created during each build, so a
/// declaration resolves the reference through <c>Require</c> on its model context to get the configured
/// resource and record it as a prerequisite.
/// </remarks>
/// <typeparam name="TResource">The type of the referenced resource.</typeparam>
/// <param name="Id">The ID of the referenced resource.</param>
public readonly record struct ResourceReference<TResource>(ResourceId Id) where TResource : IResource
{
    /// <summary>
    /// Creates a reference to a resource from the resource itself.
    /// </summary>
    /// <param name="resource">The resource to reference.</param>
    /// <returns>A reference that carries the resource's ID.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is null.</exception>
    public static implicit operator ResourceReference<TResource>(TResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return new ResourceReference<TResource>(resource.Id);
    }
}

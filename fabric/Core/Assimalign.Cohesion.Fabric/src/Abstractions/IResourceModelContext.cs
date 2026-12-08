using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the model scope and declarations already configured during this build.
/// </summary>
public interface IResourceModelContext
{
    /// <summary>
    /// Gets the model's owning tenant.
    /// </summary>
    TenantId Tenant { get; }

    /// <summary>
    /// Gets the model's owning application.
    /// </summary>
    ApplicationId Application { get; }

    /// <summary>
    /// Gets the local resources already configured during this build.
    /// </summary>
    IReadOnlyList<IResource> Resources { get; }

    /// <summary>
    /// Gets the external models resolved so far in this build.
    /// </summary>
    IReadOnlyList<IResourceModel> RemoteModels { get; }

    /// <summary>
    /// Gets a configured local resource and records it as a prerequisite of the declaration being configured.
    /// </summary>
    /// <param name="resourceId">The ID of a resource configured earlier in this build.</param>
    /// <returns>The configured resource.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="resourceId"/> has no value.</exception>
    /// <exception cref="KeyNotFoundException">The resource has not been configured in this model.</exception>
    IResource Require(ResourceId resourceId);
}

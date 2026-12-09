using System;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Composes a resource manager from a platform and providers.
/// </summary>
public interface IResourceManagerBuilder
{
    /// <summary>
    /// Sets the tenant the resource manager serves.
    /// </summary>
    /// <param name="tenant">The tenant name.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A tenant was already set.</exception>
    IResourceManagerBuilder UseTenant(TenantName tenant);

    /// <summary>
    /// Adds a provider beside the platform's own.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddProvider(IResourceManagerProvider provider);

    /// <summary>
    /// Adds a provider created from the resource manager's context.
    /// </summary>
    /// <param name="configure">Creates the provider.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddProvider(Func<IResourceManagerContext, IResourceManagerProvider> configure);

    /// <summary>
    /// Sets the platform the resource manager deploys to.
    /// </summary>
    /// <param name="platform">The platform.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddPlatform(IResourceManagerPlatform platform);

    /// <summary>
    /// Sets the provider that checks a caller's access.
    /// </summary>
    /// <param name="provider">The access provider.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddAccessProvider(IResourceAccessProvider provider);

    /// <summary>
    /// Adds a resource type the resource manager can read from a serialized model.
    /// </summary>
    /// <typeparam name="TResource">The resource type.</typeparam>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddResourceType<TResource>() where TResource : Resource, IResourceReadable<TResource>;

    /// <summary>
    /// Builds the resource manager.
    /// </summary>
    /// <returns>The resource manager.</returns>
    /// <exception cref="InvalidOperationException">A tenant was not set.</exception>
    IResourceManager Build();
}

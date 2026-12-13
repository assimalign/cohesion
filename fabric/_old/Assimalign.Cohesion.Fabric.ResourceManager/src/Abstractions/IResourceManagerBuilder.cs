using System;
using System.Diagnostics.CodeAnalysis;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Composes a resource manager from a platform and providers.
/// </summary>
public interface IResourceManagerBuilder
{
    /// <summary>
    /// Adds a provider beside the platform's own.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddProvider(IResourceProvider provider);

    /// <summary>
    /// Adds a provider created from the resource manager's context.
    /// </summary>
    /// <param name="configure">Creates the provider.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddProvider(Func<IResourceManagerContext, IResourceProvider> configure);

    /// <summary>
    /// Sets the platform the resource manager deploys to.
    /// </summary>
    /// <param name="platform">The platform.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddPlatform(IResourcePlatform platform);

    /// <summary>
    /// Sets the provider that checks a caller's access.
    /// </summary>
    /// <param name="provider">The access provider.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddAccessProvider(IResourceAccessProvider provider);

    /// <summary>
    /// Configures the actions the resource manager serves.
    /// </summary>
    /// <param name="configure">Registers typed handlers for resource actions.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder UseActions(Action<IResourceManagerPipeline> configure);

    /// <summary>
    /// Registers the declared properties that can be patched for a resource category.
    /// </summary>
    /// <typeparam name="TProperties">The declared properties type for the category.</typeparam>
    /// <param name="category">The resource category.</param>
    /// <param name="configure">Configures codecs for properties that need custom value encodings.</param>
    /// <returns>The builder.</returns>
    IResourceManagerBuilder AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(
        ResourceCategory category, Action<ResourcePatchContract<TProperties>>? configure = null) where TProperties : ResourceProperties;

    /// <summary>
    /// Builds the resource manager.
    /// </summary>
    /// <returns>The resource manager.</returns>
    /// <exception cref="InvalidOperationException">A tenant was not set.</exception>
    IResourceManager Build();
}

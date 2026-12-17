using System;
using System.Diagnostics.CodeAnalysis;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Composes the providers, platforms and contracts installed in a manager.
/// </summary>
public interface IResourceManagerApplicationBuilder
{
    /// <summary>
    /// Registers a platform instance.
    /// </summary>
    /// <param name="platform">The deployment platform.</param>
    /// <returns>The application builder.</returns>
    IResourceManagerApplicationBuilder AddPlatform(IResourceManagerPlatform platform);

    /// <summary>
    /// Registers a platform factory to run during the build.
    /// </summary>
    /// <param name="configure">The platform factory.</param>
    /// <returns>The application builder.</returns>
    IResourceManagerApplicationBuilder AddPlatform(Func<IResourceManagerApplicationContext, IResourceManagerPlatform> configure);

    /// <summary>
    /// Registers a resource provider instance.
    /// </summary>
    /// <param name="provider">The resource provider.</param>
    /// <returns>The application builder.</returns>
    IResourceManagerApplicationBuilder AddProvider(IResourceManagerProvider provider);

    /// <summary>
    /// Registers a resource provider factory to run during the build.
    /// </summary>
    /// <param name="configure">The provider factory.</param>
    /// <returns>The application builder.</returns>
    IResourceManagerApplicationBuilder AddProvider(Func<IResourceManagerApplicationContext, IResourceManagerProvider> configure);

    /// <summary>
    /// Registers the manager's access check.
    /// </summary>
    /// <param name="provider">The provider to register.</param>
    /// <returns>The manager builder.</returns>
    IResourceManagerApplicationBuilder AddAccessProvider(IResourceManagerAccessProvider provider);

    /// <summary>
    /// Registers the writable properties and optional value codecs for a category.
    /// </summary>
    /// <typeparam name="TProperties">The editable properties type.</typeparam>
    /// <param name="category">The resource category.</param>
    /// <param name="configure">Optional configuration for structured property values.</param>
    /// <returns>The manager builder.</returns>
    IResourceManagerApplicationBuilder AddPatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties>(
        ResourceCategory category, Action<ResourcePatchContract<TProperties>>? configure = null) where TProperties : ResourceProperties;

    /// <summary>
    /// Builds the resource manager from its registrations.
    /// </summary>
    /// <returns>The configured resource manager.</returns>
    IResourceManagerApplication Build();
}

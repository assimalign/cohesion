using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Collects declarations for a Fabric application.</summary>
public interface IApplicationBuilder
{
    /// <summary>Registers another application's manifest for use by resource declarations.</summary>
    /// <param name="manifest">The application manifest to import.</param>
    /// <returns>The application builder.</returns>
    IApplicationBuilder AddApplication(ApplicationManifest manifest);

    /// <summary>Queues an application manifest lookup to run before resource declarations.</summary>
    /// <param name="resolve">The callback that supplies the application manifest.</param>
    /// <returns>The application builder.</returns>
    IApplicationBuilder AddApplication(Func<IApplicationContext, ApplicationManifest> resolve);

    /// <summary>Registers a resource for the application's manifest.</summary>
    /// <param name="resource">The resource's desired state.</param>
    /// <returns>The application builder.</returns>
    IApplicationBuilder AddResource(IResource resource);

    /// <summary>Queues a callback to create a resource during application build.</summary>
    /// <param name="configure">The synchronous callback that supplies the resource.</param>
    /// <returns>The application builder.</returns>
    IApplicationBuilder AddResource(Func<IApplicationContext, IResource> configure);

    /// <summary>Resolves imported manifests, then processes resource declarations in registration order.</summary>
    /// <returns>The application, ready to start.</returns>
    IApplication Build();
}

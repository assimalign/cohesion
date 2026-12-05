using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes the owning scope, startup runner, and built model of a Fabric application.
/// </summary>
public interface IApplicationContext
{
    /// <summary>
    /// Gets the application's desired resource model after a successful build.
    /// </summary>
    /// <exception cref="InvalidOperationException">The model has yet to be built.</exception>
    IResourceModel Model { get; }

    /// <summary>
    /// Gets the tenant that owns the application.
    /// </summary>
    TenantInfo Tenant { get; }

    /// <summary>
    /// Gets information identifying the application.
    /// </summary>
    ApplicationInfo Application { get; }

    /// <summary>
    /// Gets the runner selected for startup.
    /// </summary>
    IApplicationRunner Runner { get; }
}

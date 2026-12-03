using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Exposes a Fabric application's identity, imported manifests, and local resources.</summary>
public interface IApplicationContext
{
    /// <summary>Gets the application ID.</summary>
    ApplicationId Id { get; }

    /// <summary>
    /// Gets the application name.
    /// </summary>
    ApplicationName Name { get; }

    /// <summary>Gets the tenant ID.</summary>
    TenantId TenantId { get; }

    /// <summary>Gets the tenant name.</summary>
    TenantName TenantName { get; }

    /// <summary>Gets the runner selected for startup.</summary>
    IApplicationRunner Runner { get; }

    /// <summary>Gets the application manifests resolved so far, in registration order.</summary>
    IReadOnlyList<ApplicationManifest> Applications { get; }

    /// <summary>Gets a local resource and records a prerequisite when called from a resource declaration.</summary>
    /// <typeparam name="TResource">The type of the required resource.</typeparam>
    /// <param name="id">The ID of a resource already configured in this application.</param>
    /// <returns>The configured resource.</returns>
    TResource Require<TResource>(ResourceId id) where TResource : IResource;
}

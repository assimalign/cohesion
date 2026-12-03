using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Exposes the identity, targets and services of a built fabric application.</summary>
public interface IApplicationContext
{
    /// <summary>
    /// 
    /// </summary>
    ApplicationId Id { get; }

    /// <summary>
    /// Gets the application name.
    /// </summary>
    ApplicationName Name { get; }

    /// <summary>
    /// 
    /// </summary>
    TenantId TenantId { get; }

    /// <summary>
    /// 
    /// </summary>
    TenantName TenantName { get; }


    Task<ApplicationManifest> GetAsync(ResourceId resourceId, CancellationToken cancellationToken = default);
}

using System;

namespace Assimalign.Cohesion.Fabric;

public partial struct IdentityId
{
    /// <summary>
    /// Derives a stable principal ID from the owning tenant, application, and resource.
    /// </summary>
    public static IdentityId FromResource(TenantId tenant, ApplicationId application, ResourceId resource)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tenant.Value, Guid.Empty, nameof(tenant));
        ArgumentOutOfRangeException.ThrowIfEqual(application.Value, Guid.Empty, nameof(application));
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Value, nameof(resource));
        return (IdentityId)Guid.AsDeterministicGuid($"{tenant.Value:D}/{application.Value:D}/{resource.Value}");
    }
}

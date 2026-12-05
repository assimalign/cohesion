using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a resource or addresses a tenant or application.
/// </summary>
/// <para>The address forms are:</para>
/// <code>
/// /tenants/{tenantId}
/// /tenants/{tenantId}/applications/{applicationId}
/// /tenants/{tenantId}/applications/{applicationId}/providers/{Namespace}/{type}/{name}
/// /tenants/{tenantId}/operations/{operation}
/// </code>
public partial struct ResourceId
{
    public ResourceId(ResourceName name, ResourceCategory category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        ArgumentNullException.ThrowIfNull(category);
        Value = $"{category.Value}/{name.Value}";
    }

    public ResourceId(TenantName tenantName, ApplicationName applicationName, ResourceName resourceName)
        : this($"{FromApplication(tenantName, applicationName)}/{Uri.EscapeDataString(resourceName.Value)}")
    {
    }

    private ResourceId(string value) => Value = value;

    public static ResourceId FromTenant(TenantName tenantName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantName.Value, nameof(tenantName));
        return new ResourceId($"/tenants/{Uri.EscapeDataString(tenantName.Value)}");
    }

    public static ResourceId FromApplication(TenantName tenantName, ApplicationName applicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName.Value, nameof(applicationName));
        return new ResourceId($"{FromTenant(tenantName)}/applications/{Uri.EscapeDataString(applicationName.Value)}");
    }
}

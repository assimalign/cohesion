using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies the tenant that owns a resource model.
/// </summary>
public class TenantInfo
{
    public TenantInfo(TenantName name, TenantId? id = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Id = id ?? TenantId.FromName(name);
        ArgumentOutOfRangeException.ThrowIfEqual(Id.Value, Guid.Empty, nameof(id));
    }

    public TenantName Name { get; }
    public TenantId Id { get; }
}

using System;

namespace Assimalign.Cohesion.Fabric;

public class IdentityResourceProperties : ResourceProperties
{
    private readonly IdentityResource _resource;

    internal IdentityResourceProperties(IdentityResource resource)
    {
        _resource = resource;
    }

    /// <summary>
    /// Gets the principal ID used in role assignments.
    /// </summary>
    public IdentityId IdentityId => Guid.AsDeterministicGuid(string.Join('/', _resource.Category, _resource.Name));

    /// <summary>
    /// 
    /// </summary>
    public string? Description { get; set; }
}

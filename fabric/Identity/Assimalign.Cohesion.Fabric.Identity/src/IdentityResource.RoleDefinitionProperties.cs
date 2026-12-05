using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

public sealed class IdentityRoleDefinitionResourceProperties : ResourceProperties
{
    private readonly IdentityRoleDefinitionResource _resource;

    internal IdentityRoleDefinitionResourceProperties(IdentityRoleDefinitionResource resource)
    {
        _resource = resource;
    }

    public RoleId RoleId => Guid.AsDeterministicGuid(string.Join('/', _resource.Category, _resource.Name));

    /// <summary>
    /// 
    /// </summary>
    public RoleValue RoleValue { get; set; }

    /// <summary>
    /// 
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// 
    /// </summary>
    public IList<RoleDefinitionPermission> Permissions { get; } = new List<RoleDefinitionPermission>();
}

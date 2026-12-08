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

    internal void AssignRoleId(IResourceModelContext context)
        => AssignRoleId(new ResourceAddress(context.Application, _resource.Id));

    internal void AssignRoleId(ResourceAddress address)
        => RoleId = Guid.AsDeterministicGuid(address.Value);

    /// <summary>
    /// Gets the role's ID, derived from the role's address (application included) when a model that declares the
    /// role through <c>AddRoleDefinition</c> or grants it through a role assignment is built. A build that adds it
    /// only as a plain resource and grants it nowhere assigns none, and the ID stays <see langword="default"/>.
    /// </summary>
    public RoleId RoleId { get; internal set; }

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

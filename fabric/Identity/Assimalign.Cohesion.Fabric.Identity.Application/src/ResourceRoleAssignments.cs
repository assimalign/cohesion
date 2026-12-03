using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Declares Identity role assignments scoped to one resource.</summary>
public sealed class ResourceRoleAssignments
{
    private readonly IResource _resource;

    internal ResourceRoleAssignments(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        _resource = resource;
    }

    /// <summary>Assigns a role to a principal on the resource.</summary>
    /// <param name="name">The role assignment name.</param>
    /// <param name="role">The role to assign.</param>
    /// <param name="principal">The principal receiving the role.</param>
    public void AddRole(ResourceName name, IdentityRoleDefinitionResource role, string principal)
        => _resource.Bindings.Add(IdentityResourceBinding.Create(name, role, principal));
}

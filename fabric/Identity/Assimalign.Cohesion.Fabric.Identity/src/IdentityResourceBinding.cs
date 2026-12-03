using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Grants a role to a principal on the resource to which the binding is attached.</summary>
public sealed class IdentityResourceBinding : IResourceBinding
{
    private readonly ResourceName _name;
    private readonly IdentityRoleDefinitionResource _role;
    private readonly string _principal;

    private IdentityResourceBinding(ResourceName name, IdentityRoleDefinitionResource role, string principal)
    {
        _name = name;
        _role = role;
        _principal = principal;
    }

    /// <summary>Creates an assignment binding for an existing role and a named principal.</summary>
    public static IdentityResourceBinding Create(ResourceName name, IdentityRoleDefinitionResource role, string principal)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(principal);
        return new(name, role, principal);
    }

    /// <inheritdoc />
    public IResource Bind(IResource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return new IdentityRoleAssignmentResource(_name, _role, resource, _principal);
    }
}

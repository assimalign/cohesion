namespace Assimalign.Cohesion.Fabric;

/// <summary>Represents the grant created by an Identity resource binding.</summary>
public sealed class IdentityRoleAssignmentResource : IdentityResource
{
    private static readonly ResourceCategory _category = new("Cohesion.Identity", "RoleAssignment");

    internal IdentityRoleAssignmentResource(ResourceName name, IdentityRoleDefinitionResource role, IResource scope, string principal)
        : base(name, _category)
    {
        Role = role;
        Scope = scope;
        Principal = principal;
        Bindings.Add(new RolePrerequisite(role));
    }

    /// <summary>Gets the role granted by the assignment.</summary>
    public IdentityRoleDefinitionResource Role { get; }

    /// <summary>Gets the resource on which the assignment grants permissions.</summary>
    public IResource Scope { get; }

    /// <summary>Gets the named principal receiving the grant.</summary>
    public string Principal { get; }

    private sealed class RolePrerequisite : IResourceBinding
    {
        private readonly IdentityRoleDefinitionResource _role;

        internal RolePrerequisite(IdentityRoleDefinitionResource role)
        {
            _role = role;
        }

        public IResource Bind(IResource resource) => _role;
    }
}

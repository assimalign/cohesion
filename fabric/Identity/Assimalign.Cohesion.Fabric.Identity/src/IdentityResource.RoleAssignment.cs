using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Grants a role to an identity on a named scope.
/// </summary>
public sealed class IdentityRoleAssignmentResource : Resource<IdentityRoleAssignmentResourceProperties>
{
    /// <summary>
    /// Creates an identity resource with a supplied principal ID.
    /// </summary>
    public IdentityRoleAssignmentResource(ResourceName name)
    {
        Name = name;
        Category = ResourceCategory.IdentityRoleAssignment;
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }
}

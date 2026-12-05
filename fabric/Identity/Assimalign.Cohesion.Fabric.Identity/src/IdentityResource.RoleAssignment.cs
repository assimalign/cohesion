using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Grants a role to an identity on a scope.
/// </summary>
public sealed class IdentityRoleAssignmentResource : Resource<IdentityRoleAssignmentResourceProperties>
{
    /// <summary>
    /// Creates a role assignment resource.
    /// </summary>
    /// <param name="name">The assignment name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public IdentityRoleAssignmentResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.IdentityRoleAssignment;
        Properties = new IdentityRoleAssignmentResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }
}

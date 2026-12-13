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
    public IdentityRoleAssignmentResource(ResourceName name) : base(name, ResourceCategory.IdentityRoleAssignment)
    {
        Properties = new IdentityRoleAssignmentResourceProperties();
    }

    /// <inheritdoc />
    protected override bool RequiresApplicationForDerivedState => true;

    /// <inheritdoc />
    protected override void OnPropertiesUpdated(ResourceAddress address)
        => Properties!.IdentityId = IdentityId.FromResource(new ResourceAddress(address.Scope, Properties.IdentityResourceId));
}

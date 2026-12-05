using System;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents an application identity with a principal ID scoped to its tenant and application.
/// </summary>
public sealed class IdentityResource : Resource<IdentityResourceProperties>
{
    /// <summary>
    /// Creates an identity resource.
    /// </summary>
    /// <param name="name">The identity name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public IdentityResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.Identity;
        Properties = new IdentityResourceProperties(this);
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Grants a declared role to this identity on a scope.
    /// </summary>
    /// <param name="assignmentName">The name of the role assignment resource.</param>
    /// <param name="roleId">The ID of the role definition declared in the same model.</param>
    /// <param name="scopeId">The ID of the resource on which the role is granted.</param>
    /// <returns>The identity.</returns>
    /// <exception cref="ArgumentException">A name or ID is empty or whitespace.</exception>
    /// <remarks>
    /// The assignment is applied after the identity and the role definition. The scope is recorded by ID
    /// and adds no apply prerequisite.
    /// </remarks>
    public IdentityResource AddRoleAssignment(ResourceName assignmentName, ResourceId roleId, ResourceId scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleId.Value, nameof(roleId));
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId.Value, nameof(scopeId));
        Bind(new IdentityRoleAssignmentResourceBinding(this, new IdentityRoleAssignmentResource(assignmentName), roleId, scopeId));
        return this;
    }

    internal static IdentityId GetPrincipalId(IResourceModelContext context, ResourceId identityId)
        => IdentityId.FromResource(context.Tenant.Id, context.Application.Id, identityId);

    internal void AssignPrincipal(IResourceModelContext context)
        => Properties.IdentityId = GetPrincipalId(context, Id);
}

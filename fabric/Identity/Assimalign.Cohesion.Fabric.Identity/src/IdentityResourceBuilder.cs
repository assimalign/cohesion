using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Declares identities, role definitions and role assignments on a model. A model builder exposes it as
/// <c>builder.Identity</c>.
/// </summary>
public sealed class IdentityResourceBuilder
{
    private readonly IResourceModelBuilder _builder;

    internal IdentityResourceBuilder(IResourceModelBuilder builder)
    {
        _builder = builder;
    }

    /// <summary>
    /// Declares a standalone identity whose principal ID is assigned during build.
    /// </summary>
    /// <param name="name">The identity name.</param>
    /// <param name="configure">An optional callback that configures the identity during build.</param>
    /// <returns>
    /// A reference to the identity. A later declaration resolves it with <c>context.Require(reference)</c> to get
    /// the configured identity.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    /// <remarks>
    /// The identity is created on each build, so the reference carries only the identity's ID.
    /// </remarks>
    public ResourceReference<IdentityResource> AddIdentity(ResourceName name, Action<IResourceModelContext, IdentityResource>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));

        _builder.AddResource(context =>
        {
            var identity = new IdentityResource(name);
            identity.AssignPrincipal(context);
            configure?.Invoke(context, identity);
            return identity;
        });

        return new ResourceReference<IdentityResource>(ResourceId.GetIdentityId(name));
    }


    /// <summary>
    /// Declares a role definition that role assignments can grant.
    /// </summary>
    /// <param name="name">The role name.</param>
    /// <param name="configure">An optional callback that configures the role during build.</param>
    /// <returns>
    /// A reference to the role. A later declaration resolves it with <c>context.Require(reference)</c> to get the
    /// configured role, or passes it to <see cref="IdentityResource.AddRoleAssignment(ResourceReference{IdentityRoleDefinitionResource}, ResourceId, ResourceName?)"/>.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    /// <remarks>
    /// The role is created on each build, so the reference carries only the role's ID.
    /// </remarks>
    public ResourceReference<IdentityRoleDefinitionResource> AddRoleDefinition(ResourceName name, Action<IResourceModelContext, IdentityRoleDefinitionResource>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));

        _builder.AddResource(context =>
        {
            var role = new IdentityRoleDefinitionResource(name);
            role.Properties.AssignRoleId(context);
            configure?.Invoke(context, role);
            return role;
        });

        return new ResourceReference<IdentityRoleDefinitionResource>(ResourceId.GetIdentityRoleDefinitionId(name));
    }

    /// <summary>
    /// Declares a role assignment that grants a declared role to a declared identity on a scope.
    /// </summary>
    /// <param name="name">The assignment name.</param>
    /// <param name="identityId">The ID of the identity declared in the same model.</param>
    /// <param name="roleId">The ID of the role definition declared in the same model.</param>
    /// <param name="scopeId">The ID of the resource on which the role is granted.</param>
    /// <returns>The model builder.</returns>
    /// <exception cref="ArgumentException">A name or ID is empty or whitespace.</exception>
    /// <remarks>
    /// The assignment is applied after the identity and the role definition. The scope is recorded by ID
    /// and adds no apply prerequisite.
    /// </remarks>
    public IResourceModelBuilder AddRoleAssignment(ResourceName name, ResourceId identityId, ResourceId roleId, ResourceId scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        ArgumentException.ThrowIfNullOrWhiteSpace(identityId.Value, nameof(identityId));
        ArgumentException.ThrowIfNullOrWhiteSpace(roleId.Value, nameof(roleId));
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId.Value, nameof(scopeId));

        return _builder.AddResource(context =>
        {
            var identity = context.Require<IdentityResource>(identityId);
            context.Require<IdentityRoleDefinitionResource>(roleId).Properties.AssignRoleId(context);
            identity.AssignPrincipal(context);
            var assignment = new IdentityRoleAssignmentResource(name);
            assignment.Properties.IdentityId = identity.Properties.IdentityId;
            assignment.Properties.IdentityResourceId = identity.Id;
            assignment.Properties.RoleId = roleId;
            assignment.Properties.ScopeId = scopeId;
            return assignment;
        });
    }

}

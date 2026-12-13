using System;
using System.Globalization;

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
    /// <remarks>
    /// The identity has no principal ID until a model that declares it through <c>AddIdentity</c>,
    /// <c>WithIdentity</c> or a role assignment is built. Adding it to a model only as a plain resource assigns
    /// none, and reading <see cref="IdentityResourceProperties.IdentityId"/> then throws.
    /// </remarks>
    /// <param name="name">The identity name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public IdentityResource(ResourceName name) : base(name, ResourceCategory.Identity)
    {
        Properties = new IdentityResourceProperties(this);
    }


    /// <inheritdoc />
    protected override bool RequiresApplicationForDerivedState => true;

    /// <inheritdoc />
    protected override void OnPropertiesUpdated(ResourceAddress address)
        => Properties!.IdentityId = IdentityId.FromResource(address);

    /// <summary>
    /// Grants a declared role to this identity on a scope.
    /// </summary>
    /// <param name="assignmentName">The name of the role assignment resource.</param>
    /// <param name="roleId">The ID of the role definition declared in the same model.</param>
    /// <param name="scopeId">The ID of the resource on which the role is granted.</param>
    /// <returns>The identity.</returns>
    /// <exception cref="ArgumentException">A name or ID is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">
    /// The identity already has an assignment with this name for a different role or scope.
    /// </exception>
    /// <remarks>
    /// The assignment is applied after the identity and the role definition. The scope is recorded by ID
    /// and adds no apply prerequisite. Repeating the call with the same name, role and scope keeps the
    /// existing assignment, so a callback that runs on every build can declare it. Identity names and
    /// assignment names must be unique in a model, and <c>WithIdentity()</c> with no name uses the resource's
    /// name.
    /// </remarks>
    public IdentityResource AddRoleAssignment(ResourceName assignmentName, ResourceId roleId, ResourceId scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleId.Value, nameof(roleId));
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId.Value, nameof(scopeId));
        foreach (var binding in Bindings)
        {
            if (binding.Target is IdentityRoleAssignmentResource existing && existing.Name == assignmentName)
            {
                return existing.Properties!.RoleId == roleId && existing.Properties.ScopeId == scopeId ? this
                    : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        IdentityErrorMessages.IdentityRoleAssignmentConflict, Id, assignmentName));
            }
        }

        var assignment = new IdentityRoleAssignmentResource(assignmentName);
        assignment.Properties!.IdentityResourceId = Id;
        assignment.Properties.RoleId = roleId;
        assignment.Properties.ScopeId = scopeId;
        Bind(new ResourceBinding(assignment, ResourceBindingOrder.OwnerFirst, static (context, binding) =>
        {
            var grant = (IdentityRoleAssignmentResource)binding.Target!;
            var properties = grant.Properties!;
            context.Require<IdentityRoleDefinitionResource>(properties.RoleId).Properties!.AssignRoleId(context);
            context.Require<IdentityResource>(properties.IdentityResourceId).AssignPrincipal(context);
            grant.RefreshProperties(new ResourceAddress(context.Scope, grant.Id));
        }));
        return this;
    }

    /// <summary>
    /// Grants a declared role to this identity on a scope, naming the assignment after the identity and the role
    /// unless a name is given.
    /// </summary>
    /// <param name="role">
    /// The role definition declared in the same model: the reference <c>AddRoleDefinition</c> returns, or the
    /// role resource itself.
    /// </param>
    /// <param name="scopeId">The ID of the resource on which the role is granted.</param>
    /// <param name="assignmentName">
    /// The name of the role assignment resource. When omitted it is <c>{identity name}-{role name}</c>.
    /// </param>
    /// <returns>The identity.</returns>
    /// <exception cref="ArgumentException">The role or scope ID is empty or whitespace.</exception>
    /// <exception cref="FormatException">
    /// No assignment name is given and the derived name does not follow the name rule, for example because it is
    /// longer than 63 characters.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The identity already has an assignment with this name for a different role or scope.
    /// </exception>
    /// <remarks>
    /// The same repeat and conflict rules apply as for
    /// <see cref="AddRoleAssignment(ResourceName, ResourceId, ResourceId)"/>. A derived name is the same for every
    /// scope, so granting one role to the identity on a second scope needs an explicit assignment name.
    /// </remarks>
    public IdentityResource AddRoleAssignment(ResourceReference<IdentityRoleDefinitionResource> role, ResourceId scopeId, ResourceName? assignmentName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role.Id.Value, nameof(role));
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId.Value, nameof(scopeId));
        return AddRoleAssignment(assignmentName ?? DeriveAssignmentName(role.Id), role.Id, scopeId);
    }

    internal static IdentityId GetPrincipalId(ResourceModelContext context, ResourceId identityId)
        => IdentityId.FromResource(new ResourceAddress(context.Scope, identityId));

    internal void AssignPrincipal(ResourceModelContext context)
        => Properties!.IdentityId = GetPrincipalId(context, Id);

    private ResourceName DeriveAssignmentName(ResourceId roleId)
    {
        var derived = $"{Name.Value}-{roleId.Name.Value}";
        try
        {
            return new ResourceName(derived);
        }
        catch (FormatException exception)
        {
            throw new FormatException(string.Format(CultureInfo.CurrentCulture,
                IdentityErrorMessages.IdentityAssignmentNameInvalid, derived), exception);
        }
    }
}

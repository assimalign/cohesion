using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents an application identity with a principal ID scoped to its tenant and application.
/// </summary>
public sealed class IdentityResource : Resource<IdentityResourceProperties>, IResourceReadable<IdentityResource>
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

    /// <inheritdoc />
    static ResourceCategory IResourceReadable<IdentityResource>.Category => ResourceCategory.Identity;

    /// <inheritdoc />
    /// <remarks>The principal ID is not read: it is computed again from <paramref name="address"/>.</remarks>
    static IdentityResource IResourceReadable<IdentityResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var identity = new IdentityResource(address.Resource.Name);
        identity.Properties.Description = reader.ReadString("description");
        identity.Properties.IdentityId = IdentityId.FromResource(address);
        return identity;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
        => writer.WriteString("description", Properties.Description);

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
            if (binding is IdentityRoleAssignmentResourceBinding existing && existing.AssignmentName == assignmentName)
            {
                return existing.Grants(roleId, scopeId) ? this
                    : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                        IdentityErrorMessages.IdentityRoleAssignmentConflict, Id, assignmentName));
            }
        }

        Bind(new IdentityRoleAssignmentResourceBinding(this, new IdentityRoleAssignmentResource(assignmentName), roleId, scopeId));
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

    internal static IdentityId GetPrincipalId(IResourceModelContext context, ResourceId identityId)
        => IdentityId.FromResource(new ResourceAddress(context.Application, identityId));

    internal void AssignPrincipal(IResourceModelContext context)
        => Properties.IdentityId = GetPrincipalId(context, Id);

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

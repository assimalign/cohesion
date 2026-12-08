using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The properties of a role definition: its ID, its value, its description and the permissions it grants.
/// </summary>
public sealed class IdentityRoleDefinitionResourceProperties : ResourceProperties
{
    private readonly IdentityRoleDefinitionResource _resource;

    internal IdentityRoleDefinitionResourceProperties(IdentityRoleDefinitionResource resource)
    {
        _resource = resource;
    }

    internal void AssignRoleId(IResourceModelContext context)
        => AssignRoleId(new ResourceAddress(context.Application, _resource.Id));

    internal void AssignRoleId(ResourceAddress address)
        => RoleId = Guid.AsDeterministicGuid(address.Value);

    /// <summary>
    /// Gets the role's ID, derived from the role's address (application included) when a model that declares the
    /// role through <c>AddRoleDefinition</c> or grants it through a role assignment is built. A build that adds it
    /// only as a plain resource and grants it nowhere assigns none, and the ID stays <see langword="default"/>.
    /// </summary>
    public RoleId RoleId { get; internal set; }

    /// <summary>
    /// Gets or sets the role's value in dot notation, such as <c>User.Read</c>. The form is not checked.
    /// </summary>
    public RoleValue RoleValue { get; set; }

    /// <summary>
    /// Gets or sets a description of the role.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Gets the permissions the role grants. The role's definition reports an error for each one whose value is
    /// not "{namespace}/{type}/{operation}" when the model is validated.
    /// </summary>
    public IList<RoleDefinitionPermission> Permissions { get; } = new List<RoleDefinitionPermission>();
}

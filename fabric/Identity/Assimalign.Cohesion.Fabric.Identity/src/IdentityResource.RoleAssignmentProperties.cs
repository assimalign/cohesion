using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The properties of a role assignment: the identity that receives the role, the role, and the scope the role is
/// granted on.
/// </summary>
public class IdentityRoleAssignmentResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets the derived ID of the principal receiving the grant.
    /// </summary>
    public IdentityId IdentityId { get; internal set; }

    /// <summary>
    /// Gets or sets the ID of the identity resource receiving the grant.
    /// </summary>
    public ResourceId IdentityResourceId { get; set; }

    /// <summary>
    /// Gets or sets the ID of the role definition resource granted by the assignment.
    /// </summary>
    public ResourceId RoleId { get; set; }

    /// <summary>
    /// Gets or sets the ID of the resource on which the assignment grants the role's permissions.
    /// </summary>
    public ResourceId ScopeId { get; set; }
}

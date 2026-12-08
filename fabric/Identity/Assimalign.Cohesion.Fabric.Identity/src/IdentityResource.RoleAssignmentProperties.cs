using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public class IdentityRoleAssignmentResourceProperties : ResourceProperties
{
    /// <summary>
    /// Gets the principal receiving the grant.
    /// </summary>
    public IdentityId IdentityId { get; set; }

    /// <summary>
    /// Gets the ID of the identity resource receiving the grant.
    /// </summary>
    public ResourceId IdentityResourceId { get; set; }

    /// <summary>
    /// Gets the ID of the role granted by the assignment.
    /// </summary>
    public ResourceId RoleId { get; set; }

    /// <summary>
    /// Gets the ID of the scope on which the assignment grants permissions.
    /// </summary>
    public ResourceId ScopeId { get; set; }
}

using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A permission that a role definition grants.
/// </summary>
public record class RoleDefinitionPermission
{
    /// <summary>
    /// Gets or sets a name for the permission. It is optional.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets a description of the permission. It is optional.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Gets or sets the permission's value in the form "{namespace}/{type}/{operation}", where the operation is
    /// "read", "write", "deploy" or "actions/{verb}". A value that is missing or has another form fails the
    /// validation of the role definition.
    /// </summary>
    public string? Value { get; set; }
}

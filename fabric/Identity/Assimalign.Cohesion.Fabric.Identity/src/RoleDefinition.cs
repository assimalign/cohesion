using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Declares the permissions granted by a role.</summary>
public sealed class RoleDefinition
{
    /// <summary>Gets the permission names included in this role.</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];
}

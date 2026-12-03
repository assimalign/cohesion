using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Supplies the common access controls for a resource declaration.</summary>
public interface IFabricResourceDeclaration : IFabricDeclaration
{
    /// <summary>Sets the resource lock.</summary>
    /// <exception cref="ArgumentException">The lock is invalid.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    ResourceLock Lock { set; }

    /// <summary>Sets the role assignments scoped to the resource.</summary>
    /// <exception cref="FabricDeclarationException">The list or one of its items is null.</exception>
    /// <exception cref="InvalidOperationException">The member is already written or the declaration is closed.</exception>
    DeclarationList<RoleAssignment> RoleAssignments { set; }
}

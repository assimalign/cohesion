using System;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authorization.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Pairs a role with the principal receiving it.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost constructs a role assignment with target-typed new(...).
public sealed class RoleAssignment
{
    /// <summary>
    /// Creates a role assignment for the specified principal.
    /// </summary>
    /// <param name="role">The role to assign.</param>
    /// <param name="principal">The principal receiving the role.</param>
    /// <exception cref="ArgumentException">The role or the principal is null.</exception>
    public RoleAssignment(Role role, Principal principal)
    {
        if (role is null || principal is null)
        {
            throw new ArgumentException(ErrorMessages.RoleAssignmentIncomplete);
        }
        Role = role;
        Principal = principal;
    }

    /// <summary>
    /// Gets the assigned role.
    /// </summary>
    public Role Role { get; }
    /// <summary>
    /// Gets the principal receiving the role.
    /// </summary>
    public Principal Principal { get; }

    internal bool Same(RoleAssignment other) => Role.Name == other.Role.Name && Principal == other.Principal;
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authorization.ErrorMessages;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Validates role assignments at the AppHost declaration and build boundaries.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RoleChecks
{
    internal static string Area(ResourceTypeName type) => type.Value.Split('/')[0];

    /// <summary>Checks a proposed application assignment for ownership and duplicates.</summary>
    /// <param name="assignment">The proposed assignment.</param>
    /// <param name="assignments">The existing application assignments.</param>
    /// <param name="ownerToken">The identity of the assigning builder.</param>
    /// <param name="applicationName">The name of the assigning application.</param>
    /// <exception cref="InvalidOperationException">The assignment is duplicated or the role belongs to another application.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void CheckApplicationAssignment(
        RoleAssignment assignment, IReadOnlyList<RoleAssignment> assignments, object ownerToken, string applicationName)
    {
        CheckOwner(assignment.Role, ownerToken, applicationName);
        if (assignments.Any(assignment.Same))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateApplicationRoleAssignment,
                assignment.Role.Name, assignment.Principal.Kind, assignment.Principal.Name));
        }
    }

    /// <summary>Checks resource assignments for ownership, scope, and duplicates.</summary>
    /// <param name="type">The type of the resource receiving the assignments.</param>
    /// <param name="assignments">The resource assignments in declaration order.</param>
    /// <param name="ownerToken">The identity of the assigning builder.</param>
    /// <param name="applicationName">The name of the assigning application.</param>
    /// <param name="refuse">Adds resource context to a refusal.</param>
    /// <exception cref="InvalidOperationException">An assignment is duplicated, foreign, or outside the role's scope.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RefuseResourceAssignments(
        ResourceTypeName type, IReadOnlyList<RoleAssignment> assignments, object ownerToken, string applicationName,
        Func<string, InvalidOperationException> refuse)
    {
        var area = Area(type);
        for (var index = 0; index < assignments.Count; index++)
        {
            var assignment = assignments[index];
            var role = assignment.Role;
            CheckOwner(role, ownerToken, applicationName);
            if (role is CustomRole custom && !custom.Covers(area))
            {
                var reach = custom.Reach;
                throw refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CustomRoleAreaMismatch,
                    role.Name, type, string.Join(" and ", reach), string.Join(" or ", reach)));
            }
            if (!role.Covers(area))
            {
                throw refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RoleAreaMismatch, role.Name, role.Areas[0], type, area));
            }
            if (role is CustomRole typed && !typed.Grants(type))
            {
                var types = typed.TypesOf(area);
                throw refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CustomRoleTypeMismatch,
                    role.Name, type, area, string.Join(" and ", types), string.Join(" or ", types)));
            }
            if (assignments.Take(index).Any(assignment.Same))
            {
                throw refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateResourceRoleAssignment,
                    role.Name, assignment.Principal.Kind, assignment.Principal.Name));
            }
        }
    }

    /// <summary>Checks that application assignments grant at least one declared resource type.</summary>
    /// <param name="assignments">The application assignments in declaration order.</param>
    /// <param name="declaredTypes">The resource types declared by the application.</param>
    /// <param name="applicationName">The name of the assigning application.</param>
    /// <exception cref="InvalidOperationException">A role grants no declared resource type.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RefuseRolesOfAbsentAreas(
        IReadOnlyList<RoleAssignment> assignments, IReadOnlyList<ResourceTypeName> declaredTypes, string applicationName)
    {
        var declaredAreas = declaredTypes.Select(Area).ToArray();
        var absent = assignments.FirstOrDefault(assignment => assignment.Role.Areas.Count > 0
            && !assignment.Role.Areas.Any(declaredAreas.Contains));
        if (absent is not null)
        {
            var message = absent.Role is CustomRole ? ErrorMessages.ApplicationCustomRoleAreaMismatch : ErrorMessages.ApplicationRoleAreaMismatch;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, message,
                absent.Role.Name, string.Join(" and ", absent.Role.Areas), applicationName));
        }

        if (assignments.FirstOrDefault(assignment => assignment.Role is CustomRole { Areas.Count: > 0 } custom
            && !declaredTypes.Any(custom.Grants)) is { Role: CustomRole idle })
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ApplicationRoleTypeMismatch,
                idle.Name, string.Join(" and ", idle.Reach), applicationName));
        }
    }

    private static void CheckOwner(Role role, object ownerToken, string applicationName)
    {
        if (role is CustomRole custom && !ReferenceEquals(custom.OwnerToken, ownerToken))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignBuilderRole,
                role.Name, custom.OwnerName, applicationName));
        }
    }
}

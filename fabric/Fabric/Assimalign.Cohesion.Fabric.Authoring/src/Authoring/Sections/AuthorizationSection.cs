using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares custom roles and application-wide role assignments.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class AuthorizationSection
{
    private readonly IFabricApplicationBuilder _app;
    private readonly List<RoleAssignment> _assignments = new();
    private readonly List<CustomRole> _definitions = new();

    /// <summary>Creates the authorization section owned by the application builder.</summary>
    /// <param name="app">The owning builder.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public AuthorizationSection(IFabricApplicationBuilder app)
    {
        this._app = app;
    }

    internal IReadOnlyList<CustomRole> Definitions => _definitions.AsReadOnly();
    internal int Count => _assignments.Count;

    /// <summary>
    /// Defines a custom role scoped to this application.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="declaration">The declaration to apply.</param>
    /// <returns>The custom role that can be assigned in this application.</returns>
    /// <exception cref="ArgumentException">The role name is invalid or reserved, or the declaration input is invalid.</exception>
    /// <exception cref="InvalidOperationException">The builder ran, the role is duplicated, or the role grants no permissions.</exception>
    [OverloadResolutionPriority(1)]
    public CustomRole AddRoleDefinition(string name, RoleDefinitionDeclaration declaration)
        => Define(name, () => Callback.Object(name, declaration));

    /// <summary>
    /// Defines a custom role from its description and an optional configuration callback.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="description">The purpose of the role.</param>
    /// <param name="configure">The optional synchronous callback that configures the declaration.</param>
    /// <returns>The custom role that can be assigned in this application.</returns>
    /// <exception cref="ArgumentException">The role name is invalid or reserved, or the declaration input is invalid.</exception>
    /// <exception cref="InvalidOperationException">The builder ran, the role is duplicated, or the role grants no permissions.</exception>
    public CustomRole AddRoleDefinition(
        string name, string description, Action<RoleDefinitionDeclaration>? configure = null)
        => Define(name, () => Callback.Run(name, new() { Description = description }, configure));

    private CustomRole Define(string name, Func<RoleDefinitionDeclaration> read)
    {
        _app.RefuseAfterBuild("A role definition");
        Names.Check(name, "a role name");
        if (Roles.Reserved(name) is { } predefined)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReservedRoleName, name, predefined));
        }
        var declaration = read();
        if (_definitions.Exists(other => other.Name == name))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateRoleDefinition, name, _app.Name));
        }
        var role = declaration.Define(_app, name);
        _definitions.Add(role);
        return role;
    }

    /// <summary>
    /// Assigns a role to a principal across this application.
    /// </summary>
    /// <param name="role">The role to assign.</param>
    /// <param name="principal">The principal receiving the role.</param>
    /// <exception cref="ArgumentException">The role or principal is null.</exception>
    /// <exception cref="InvalidOperationException">The builder ran, the assignment is duplicated, or the role belongs to another application.</exception>
    public void AddRoleAssignment(Role role, Principal principal)
    {
        _app.RefuseAfterBuild("A role assignment");
        var assignment = new RoleAssignment(role, principal);
        Mine(role);
        if (_assignments.Exists(assignment.Same))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateApplicationRoleAssignment, role.Name, principal.Kind, principal.Name));
        }
        _assignments.Add(assignment);
    }

    internal void Mine(Role role)
    {
        if (role is CustomRole { Owner: var owner } && !ReferenceEquals(owner, _app))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ForeignBuilderRole, role.Name, owner.Name, _app.Name));
        }
    }

    /// <summary>Validates the application roles against the resource types declared by the application.</summary>
    /// <param name="types">The resource types in the application.</param>
    /// <exception cref="InvalidOperationException">A role grants no declared resource type.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void RefuseRolesOfAbsentAreas(IReadOnlyList<ResourceTypeName> declaredTypes)
    {
        var declaredAreas = declaredTypes.Select(type => Names.Area(type)).ToArray();
        var absent = _assignments.Find(a => a.Role.Areas.Count > 0 && !a.Role.Areas.Any(declaredAreas.Contains));
        if (absent is not null)
        {
            throw new InvalidOperationException(absent.Role is CustomRole
            ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ApplicationCustomRoleAreaMismatch, absent.Role.Name, string.Join(" and ", absent.Role.Areas), _app.Name)
            : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ApplicationRoleAreaMismatch, absent.Role.Name, string.Join(" and ", absent.Role.Areas), _app.Name));
        }

        if (_assignments.Find(a => a.Role is CustomRole { Areas.Count: > 0 } custom
            && !declaredTypes.Any(custom.Grants)) is { Role: CustomRole idle })
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ApplicationRoleTypeMismatch, idle.Name, string.Join(" and ", idle.Reach), _app.Name));
        }
    }
}

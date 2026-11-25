using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares custom roles and application-wide role assignments.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class AuthorizationSection
{
    private static readonly ConditionalWeakTable<IFabricApplicationBuilder, object> _ownerTokens = new();

    private readonly IFabricApplicationBuilder _app;
    private readonly object _ownerToken;
    private readonly List<RoleAssignment> _assignments = new();
    private readonly List<CustomRole> _definitions = new();

    /// <summary>Creates the authorization section owned by the application builder.</summary>
    /// <param name="app">The owning builder.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public AuthorizationSection(IFabricApplicationBuilder app)
    {
        this._app = app;
        _ownerToken = _ownerTokens.GetOrCreateValue(app);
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
        Roles.CheckName(name);
        var declaration = read();
        if (_definitions.Exists(other => other.Name == name))
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateRoleDefinition, name, _app.Name));
        }
        var role = declaration.Define(_ownerToken, _app.Name, name);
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
        RoleChecks.CheckApplicationAssignment(assignment, _assignments, _ownerToken, _app.Name);
        _assignments.Add(assignment);
    }

    internal void RefuseResourceAssignments(
        ResourceTypeName type, RoleAssignment[] assignments, Func<string, InvalidOperationException> refuse)
        => RoleChecks.RefuseResourceAssignments(type, assignments, _ownerToken, _app.Name, refuse);

    /// <summary>Validates the application roles against the resource types declared by the application.</summary>
    /// <param name="types">The resource types in the application.</param>
    /// <exception cref="InvalidOperationException">A role grants no declared resource type.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void RefuseRolesOfAbsentAreas(IReadOnlyList<ResourceTypeName> declaredTypes)
        => RoleChecks.RefuseRolesOfAbsentAreas(_assignments, declaredTypes, _app.Name);
}

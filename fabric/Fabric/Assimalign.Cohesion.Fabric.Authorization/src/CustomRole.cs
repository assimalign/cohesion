using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a role defined by the current application.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API returns a distinct custom role handle.
public sealed class CustomRole : Role
{
    private readonly PredefinedRole? _basedOn;
    private readonly Permission[] _permissions;

    /// <summary>Creates a role defined by an AppHost declaration.</summary>
    /// <param name="ownerToken">The identity of the builder that defined the role.</param>
    /// <param name="ownerName">The name of the application that defined the role.</param>
    /// <param name="name">The role name.</param>
    /// <param name="description">The purpose of the role.</param>
    /// <param name="basedOn">The predefined base role, if supplied.</param>
    /// <param name="permissions">The additional permissions granted by the role.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public CustomRole(
        object ownerToken, string ownerName, string name, string description, PredefinedRole? basedOn, Permission[] permissions)
        : base(name)
    {
        OwnerToken = ownerToken;
        OwnerName = ownerName;
        Description = description;
        this._basedOn = basedOn;
        this._permissions = (Permission[])permissions.Clone();
    }

    internal object OwnerToken { get; }
    internal string OwnerName { get; }
    internal string Description { get; }

    internal override IReadOnlyList<string> Areas => _basedOn is { Area: null }
        ? []
        : [.. _permissions.Select(permission => permission.Area).Prepend(_basedOn?.Area).OfType<string>().Distinct()];

    internal bool Grants(ResourceTypeName type)
        => _basedOn is { } role && (role.Area is null || role.Area == RoleChecks.Area(type))
            || _permissions.Any(permission => permission.Type == type);

    internal string[] TypesOf(string area)
        => [.. _permissions.Where(permission => permission.Area == area).Select(permission => permission.Type.Value)
            .Distinct()];

    internal string[] Reach
        => [.. _permissions.Where(permission => permission.Area != _basedOn?.Area)
            .Select(permission => permission.Type.Value).Prepend(_basedOn?.Area).OfType<string>().Distinct()];

    /// <summary>Formats the role definition for the AppHost runner.</summary>
    /// <returns>The role's base and permission description.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe()
        => $"defines role {Name}: "
            + (_basedOn is null ? "no base" : $"based on {_basedOn.Name}")
            + (_permissions.Length == 0 ? "" : ", adds " + string.Join(", ", _permissions.Select(permission
                => permission.Name + (permission.IsSensitive ? " (Sensitive)" : ""))))
            + ": admitted only if the deploy's sender holds every right the role resolves to, or is an Owner of "
            + "the environment and sends --escalate";
}

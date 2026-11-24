using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies a role defined by the current application.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API returns a distinct custom role handle.
public sealed class CustomRole : Role
{
    private readonly PredefinedRole? _basedOn;
    private readonly Permission[] _permissions;

    internal CustomRole(
        CohesionApplicationBuilder owner, string name, string description, PredefinedRole? basedOn, Permission[] permissions)
        : base(name)
    {
        Owner = owner;
        Description = description;
        this._basedOn = basedOn;
        this._permissions = permissions;
    }

    internal CohesionApplicationBuilder Owner { get; }
    internal string Description { get; }
    internal PredefinedRole? BasedOn => _basedOn;
    internal IReadOnlyList<Permission> Permissions => Array.AsReadOnly(_permissions);

    internal override IReadOnlyList<string> Areas => _basedOn is { Area: null }
        ? []
        : [.. _permissions.Select(permission => permission.Area).Prepend(_basedOn?.Area).OfType<string>().Distinct()];

    internal bool Grants(ResourceTypeName type)
        => _basedOn is { } role && (role.Area is null || role.Area == Names.Area(type))
            || _permissions.Any(permission => permission.Type == type);

    internal string[] TypesOf(string area)
        => [.. _permissions.Where(permission => permission.Area == area).Select(permission => permission.Type.Value)
            .Distinct()];

    internal string[] Reach
        => [.. _permissions.Where(permission => permission.Area != _basedOn?.Area)
            .Select(permission => permission.Type.Value).Prepend(_basedOn?.Area).OfType<string>().Distinct()];

    internal string Describe()
        => $"defines role {Name}: "
            + (_basedOn is null ? "no base" : $"based on {_basedOn.Name}")
            + (_permissions.Length == 0 ? "" : ", adds " + string.Join(", ", _permissions.Select(permission
                => permission.Name + (permission.IsSensitive ? " (Sensitive)" : ""))))
            + ": admitted only if the deploy's sender holds every right the role resolves to, or is an Owner of "
            + "the environment and sends --escalate";
}

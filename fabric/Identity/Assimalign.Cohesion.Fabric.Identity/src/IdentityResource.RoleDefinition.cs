using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Represents an application role that can be used in a resource binding.</summary>
public sealed class IdentityRoleDefinitionResource : IdentityResource
{
    private static readonly ResourceCategory _category = new("Cohesion.Identity", "RoleDefinition");

    /// <summary>Creates a role resource from its name and permissions.</summary>
    public IdentityRoleDefinitionResource(ResourceName name, RoleDefinition definition)
        : base(name, _category)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Definition = new RoleDefinition
        {
            Permissions = Array.AsReadOnly(definition.Permissions.ToArray()),
        };
    }

    /// <summary>Gets the role definition captured by this declaration.</summary>
    public RoleDefinition Definition { get; }

    /// <summary>Gets the resource ID used for a role definition with the supplied name.</summary>
    /// <param name="name">The name of the role definition.</param>
    /// <returns>The typed resource ID.</returns>
    public static ResourceId GetId(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return GetResourceId(_category, name);
    }
}

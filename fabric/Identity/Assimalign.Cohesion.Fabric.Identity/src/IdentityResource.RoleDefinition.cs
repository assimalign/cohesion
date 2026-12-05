using System;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents an application role that can be used in a resource binding.
/// </summary>
public sealed class IdentityRoleDefinitionResource : Resource<IdentityRoleDefinitionResourceProperties>
{
    /// <summary>
    /// Creates an identity resource with a supplied principal ID.
    /// </summary>
    public IdentityRoleDefinitionResource(ResourceName name)
    {
        Name = name;
        Category = ResourceCategory.IdentityRoleDefinition;
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }
}

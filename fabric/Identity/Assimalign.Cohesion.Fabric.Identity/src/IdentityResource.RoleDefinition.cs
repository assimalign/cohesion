using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents an application role that role assignments can grant.
/// </summary>
public sealed class IdentityRoleDefinitionResource : Resource<IdentityRoleDefinitionResourceProperties>
{
    /// <summary>
    /// Creates a role definition resource.
    /// </summary>
    /// <param name="name">The role name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public IdentityRoleDefinitionResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.IdentityRoleDefinition;
        Properties = new IdentityRoleDefinitionResourceProperties(this);
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <summary>
    /// Gets the model ID of a role definition with the supplied name.
    /// </summary>
    /// <param name="name">The role name.</param>
    /// <returns>The resource ID.</returns>
    public static ResourceId GetId(ResourceName name) => new(name, ResourceCategory.IdentityRoleDefinition);
}

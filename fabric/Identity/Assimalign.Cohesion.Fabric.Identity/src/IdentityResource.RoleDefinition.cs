using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents an application role that role assignments can grant.
/// </summary>
public sealed class IdentityRoleDefinitionResource : Resource<IdentityRoleDefinitionResourceProperties>, IResourceReadable<IdentityRoleDefinitionResource>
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

    /// <inheritdoc />
    static ResourceCategory IResourceReadable<IdentityRoleDefinitionResource>.Category => ResourceCategory.IdentityRoleDefinition;

    /// <inheritdoc />
    /// <remarks>The role ID is not read: it is computed again from <paramref name="address"/>.</remarks>
    static IdentityRoleDefinitionResource IResourceReadable<IdentityRoleDefinitionResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var role = new IdentityRoleDefinitionResource(address.Resource.Name);
        var properties = role.Properties;
        if (reader.ReadString("roleValue") is { } roleValue)
        {
            properties.RoleValue = roleValue;
        }
        properties.Description = reader.ReadString("description");
        if (reader.TryReadProperty("permissions", out var permissions) && !permissions.IsNull)
        {
            foreach (var permission in permissions.ReadItems())
            {
                properties.Permissions.Add(new RoleDefinitionPermission
                {
                    Name = permission.ReadString("name"),
                    Description = permission.ReadString("description"),
                    Value = permission.ReadString("value"),
                });
            }
        }
        properties.AssignRoleId(address);
        return role;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteString("roleValue", Properties.RoleValue.Value);
        writer.WriteString("description", Properties.Description);
        writer.WriteStartArray("permissions");
        foreach (var permission in Properties.Permissions)
        {
            writer.WriteStartObject();
            writer.WriteString("name", permission.Name);
            writer.WriteString("description", permission.Description);
            writer.WriteString("value", permission.Value);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn) => new IdentityRoleDefinitionResourceDefinition(this, dependsOn);
}

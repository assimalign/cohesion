using System;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Grants a role to an identity on a scope.
/// </summary>
public sealed class IdentityRoleAssignmentResource : Resource<IdentityRoleAssignmentResourceProperties>, IResourceReadable<IdentityRoleAssignmentResource>
{
    /// <summary>
    /// Creates a role assignment resource.
    /// </summary>
    /// <param name="name">The assignment name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    public IdentityRoleAssignmentResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.IdentityRoleAssignment;
        Properties = new IdentityRoleAssignmentResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    /// <inheritdoc />
    static ResourceCategory IResourceReadable<IdentityRoleAssignmentResource>.Category => ResourceCategory.IdentityRoleAssignment;

    /// <inheritdoc />
    /// <remarks>
    /// The identity's principal ID is not read: it is computed again from the application of <paramref name="address"/>
    /// and the identity's resource ID.
    /// </remarks>
    static IdentityRoleAssignmentResource IResourceReadable<IdentityRoleAssignmentResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var assignment = new IdentityRoleAssignmentResource(address.Resource.Name);
        var properties = assignment.Properties;
        properties.IdentityResourceId = Required(reader, "identityResourceId", address);
        properties.IdentityId = IdentityId.FromResource(new ResourceAddress(address.Application, properties.IdentityResourceId));
        properties.RoleId = Required(reader, "roleId", address);
        properties.ScopeId = Required(reader, "scopeId", address);
        return assignment;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteString("identityResourceId", Properties.IdentityResourceId.Value);
        writer.WriteString("roleId", Properties.RoleId.Value);
        writer.WriteString("scopeId", Properties.ScopeId.Value);
    }

    private static string Required(ResourceModelReader reader, string name, ResourceAddress address)
        => reader.ReadString(name) ?? throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
            IdentityErrorMessages.PropertyRequired, name, address.Resource));
}

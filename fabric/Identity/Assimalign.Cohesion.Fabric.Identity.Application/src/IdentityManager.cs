using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Declares Identity resources for an AppHost.</summary>
public sealed class IdentityManager
{
    private readonly IApplicationBuilder _builder;

    internal IdentityManager(IApplicationBuilder builder)
    {
        _builder = builder;
    }

    /// <summary>Registers a role definition to create during application build.</summary>
    /// <param name="name">The role name.</param>
    /// <param name="definition">The role definition.</param>
    /// <returns>The application builder.</returns>
    public IApplicationBuilder AddRoleDefinition(ResourceName name,
        RoleDefinition? definition = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _builder.AddResource(_ => new IdentityRoleDefinitionResource(name, definition ?? new RoleDefinition()));
    }
}

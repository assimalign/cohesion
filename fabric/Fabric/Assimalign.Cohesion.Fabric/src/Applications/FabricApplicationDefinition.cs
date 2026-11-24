using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// What an <see cref="IFabricApplicationRunner"/> receives: an application whose arguments and declarations
/// <see cref="CohesionApplicationBuilder.RunAsync"/> has already checked.
/// </summary>
/// <remarks>
/// The definition is read-only and carries the identities of the declared resources, not the declarations
/// themselves, so it gives no way to read back a value an AppHost assigned. The document a runner emits is a later
/// stage's contract.
/// </remarks>
public sealed class FabricApplicationDefinition
{
    private readonly IReadOnlyList<DeclarationContext> _resources;
    private readonly AuthorizationSection _authorization;
    private readonly EnvironmentSection _environment;

    internal FabricApplicationDefinition(
        string name,
        IReadOnlyList<Platform> targetPlatforms,
        string command,
        string? optionValue,
        IReadOnlyList<DeclarationContext> resources,
        AuthorizationSection authorization,
        EnvironmentSection environment)
    {
        Name = name;
        TargetPlatforms = targetPlatforms;
        Command = command;
        OptionValue = optionValue;
        _resources = resources;
        _authorization = authorization;
        _environment = environment;
        Resources = Array.AsReadOnly(resources.Select(resource => resource.Identity).ToArray());
    }

    /// <summary>
    /// Gets the application name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the platforms the application targets.
    /// </summary>
    public IReadOnlyList<Platform> TargetPlatforms { get; }

    /// <summary>
    /// Gets the command: <c>run</c>, <c>emit</c>, <c>what-if</c> or <c>deploy</c>.
    /// </summary>
    public string Command { get; }

    /// <summary>
    /// Gets the value of the command's option (the platform of <c>emit --view</c> or the environment of
    /// <c>what-if --env</c> and <c>deploy --env</c>), or <see langword="null"/> when none was given.
    /// </summary>
    public string? OptionValue { get; }

    /// <summary>
    /// Gets the identities of the declared resources, in declaration order.
    /// </summary>
    public IReadOnlyList<ResourceIdentity> Resources { get; }

    internal int RoleAssignmentCount => _authorization.Count;

    internal IEnumerable<string> DescribeRoleDefinitions() => _authorization.Definitions.Select(role => role.Describe());

    internal IEnumerable<string> DescribeResources() => _resources.Select(resource => resource.Describe());

    internal IEnumerable<string> EnvironmentReads() => _environment.Reads();
}

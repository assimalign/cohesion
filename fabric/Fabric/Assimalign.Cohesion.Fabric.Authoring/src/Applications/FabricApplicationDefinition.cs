using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

using Assimalign.Cohesion.Fabric.Providers;

namespace Assimalign.Cohesion.Fabric.Authoring;

/// <summary>
/// An application whose arguments and declarations have been checked for its runner.
/// </summary>
/// <remarks>
/// The definition is read-only and carries the identities of the declared resources, not the declarations
/// themselves, so it gives no way to read back a value an AppHost assigned. The document a runner emits is a later
/// stage's contract.
/// </remarks>
public sealed class FabricApplicationDefinition
{
    private readonly IReadOnlyList<(ResourceIdentity Identity, string Description)> _resources;
    private readonly AuthorizationSection _authorization;
    private readonly EnvironmentSection _environment;

    /// <summary>Captures a validated application and the command its runner will execute.</summary>
    /// <param name="name">The application name.</param>
    /// <param name="targetPlatforms">The platforms the application targets.</param>
    /// <param name="command">The command selected by the AppHost.</param>
    /// <param name="optionValue">The command option, if any.</param>
    /// <param name="resources">The resource identities and descriptions recorded at build time.</param>
    /// <param name="authorization">The built application authorization section.</param>
    /// <param name="environment">The built application environment section.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricApplicationDefinition(
        string name,
        IReadOnlyList<Platform> targetPlatforms,
        string command,
        string? optionValue,
        IReadOnlyList<(ResourceIdentity Identity, string Description)> resources,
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

    /// <summary>Gets the number of assignments at application scope.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int RoleAssignmentCount => _authorization.Count;

    /// <summary>Formats the application role definitions for diagnostics.</summary>
    /// <returns>The role descriptions.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IEnumerable<string> DescribeRoleDefinitions() => _authorization.Definitions.Select(role => role.Describe());

    /// <summary>Formats the recorded resource declarations for diagnostics.</summary>
    /// <returns>The declaration descriptions.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IEnumerable<string> DescribeResources() => _resources.Select(resource => resource.Description);

    /// <summary>Lists the requests to read resources from external applications.</summary>
    /// <returns>The external resource names in request order.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public IEnumerable<string> EnvironmentReads() => _environment.Reads();
}

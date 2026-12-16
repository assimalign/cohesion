using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Workloads;

/// <summary>
/// Maps platform-assigned workload values to the Cohesion runtime environment contract.
/// </summary>
public static class WorkloadEnvironment
{
    /// <summary>
    /// Creates the environment a platform hands to a workload.
    /// </summary>
    /// <remarks>
    /// <c>COHESION_RESOURCE</c> contains the full address. <c>COHESION_APPLICATION</c> is set for application scopes only.
    /// </remarks>
    /// <param name="address">The workload's resource address.</param>
    /// <param name="platform">The platform running the workload.</param>
    /// <param name="tier">The entry tier, or null for the primary entry.</param>
    /// <param name="endpoints">The endpoint names and the addresses assigned by the platform.</param>
    /// <param name="mounts">The volume names and paths as seen by the program.</param>
    /// <param name="settings">The resolved workload settings.</param>
    /// <returns>The variables keyed by their runtime contract names.</returns>
    public static IReadOnlyDictionary<string, string> Create(
        ResourceAddress address,
        PlatformName platform,
        string? tier,
        IEnumerable<(string Name, string Host, int Port, string? Scheme)> endpoints,
        IEnumerable<(string Name, string Path)> mounts,
        IEnumerable<KeyValuePair<string, string>> settings)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AppEnvironment.Variables.Resource] = address.Value,
            [AppEnvironment.Variables.Platform] = platform.Value,
        };

        if (address.Scope.IsApplication(out var application))
        {
            variables.Add(AppEnvironment.Variables.Application, application.Name.Value);
        }
        if (!string.IsNullOrEmpty(tier))
        {
            variables.Add(AppEnvironment.Variables.Tier, tier);
        }
        foreach (var (name, host, port, scheme) in endpoints)
        {
            variables.Add(AppEnvironment.Variables.Endpoint(name, "HOST"), host);
            variables.Add(AppEnvironment.Variables.Endpoint(name, "PORT"), port.ToString(CultureInfo.InvariantCulture));
            if (scheme is not null)
            {
                variables.Add(AppEnvironment.Variables.Endpoint(name, "SCHEME"), scheme);
            }
        }
        foreach (var (name, path) in mounts)
        {
            variables.Add(AppEnvironment.Variables.Mount(name), path);
        }
        foreach (var setting in settings)
        {
            variables.Add(AppEnvironment.Variables.Configuration(setting.Key), setting.Value);
        }
        return variables;
    }
}

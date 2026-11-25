using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Authoring;

namespace Assimalign.Cohesion.Fabric.Hosting.Internal;

// The runner used when no SDK registered one: it prints what was declared and where each value came from.
internal sealed class DefaultFabricApplicationRunner : IFabricApplicationRunner
{
    public Task<int> RunAsync(FabricApplicationDefinition application, CancellationToken cancellationToken = default)
    {
        Console.WriteLine($"{application.Command}: application {application.Name}, {application.Resources.Count} declarations, platforms "
            + $"{string.Join(", ", application.TargetPlatforms)}, role assignments at application scope: "
            + application.RoleAssignmentCount);
        foreach (var role in application.DescribeRoleDefinitions())
        {
            Console.WriteLine("  " + role);
        }
        foreach (var resource in application.DescribeResources())
        {
            Console.WriteLine("  " + resource);
        }
        foreach (var read in application.EnvironmentReads())
        {
            Console.WriteLine($"  reads {read}: admitted only if its owner lists \"{application.Name}\" in AllowBind on it");
        }
        return Task.FromResult(0);
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.Web;

namespace Playground.AppHost;

internal sealed class ResourceManagerRunner : IApplicationRunner
{
    public Task RunAsync(ApplicationManifest manifest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = ResourceManagerManifest.Create(manifest);

        Console.WriteLine("Manifest resources:");
        foreach (var entry in manifest.Entries)
        {
            var resource = entry.Resource;
            Console.WriteLine($"  {resource.Id}");
            if (entry.Requires.Count > 0)
            {
                Console.WriteLine($"    Requires: {string.Join(", ", entry.Requires)}");
            }
            if (resource is IProgramResource program)
            {
                Console.WriteLine($"    Project: {program.ProjectPath}");
                Console.WriteLine($"    Assembly: {program.AssemblyName}");
            }
            if (resource is WebResource web)
            {
                Console.WriteLine($"    Web origins: {string.Join(", ", web.Settings.Cors.AllowedOrigins)}");
                switch (web.Settings.UpstreamUrl)
                {
                    case ResourceValue<Uri>.Literal literal:
                        Console.WriteLine($"    Upstream URL (literal): {literal.Value}");
                        break;
                    case ResourceValue<Uri>.Output output:
                        var reference = output.Reference;
                        Console.WriteLine($"    Upstream URL (output): {reference.Tenant}/{reference.Application}/{reference.Resource}#{reference.OutputName}");
                        break;
                }
            }
        }

        Console.WriteLine("Apply order:");
        foreach (var resource in plan.ApplyOrder)
        {
            Console.WriteLine($"  {resource.Id}");
        }

        return Task.CompletedTask;
    }
}

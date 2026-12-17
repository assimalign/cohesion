using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;

internal static class TestResources
{
    internal const string Project = "programs/Worker/Worker.csproj";
    internal const string DisplayPrefix = "Cohesion Test [Fabric.ResourceManager.InProcess] - ";

    internal static ApplicationId Application { get; } = new(new TenantId("test-tenant"), "test-app");

    internal static ProviderResourceOperationContext Context(Resource resource, IReadOnlyDictionary<ResourceOutputReference, string>? outputs = null)
        => new()
        {
            Address = new ResourceAddress(Application, resource.Id),
            Resource = resource,
            Plan = new ProviderResourcePlan(),
            Outputs = outputs ?? new Dictionary<ResourceOutputReference, string>(),
        };

    internal static WorkloadResource Workload(ResourceName name = default)
    {
        var workload = new WorkloadResource(name.Value is null ? (ResourceName)"worker" : name);
        workload.Properties!.Program = new ProgramInfo { ProjectPath = Project, AssemblyName = "Different.AssemblyName" };
        return workload;
    }

    internal static IResourceManagerProvider Workloads(InProcessPlatform platform)
        => platform.Providers.Single(provider => provider.Category == ResourceCategory.Workload);

    internal static async Task<T> ObserveAsync<T>(Func<ValueTask<T>> observe, Func<T, bool> complete)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var value = await observe();
            if (complete(value))
            {
                return value;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
    }
}

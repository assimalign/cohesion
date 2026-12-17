using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.InProcess;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Workloads.Tests;

public sealed class WorkloadResourceProviderTests
{
    [Fact(DisplayName = "Cohesion Test [Workloads] - Plan: Should dispatch image and project resources to the platform")]
    public async Task PlanAsync_Workload_ShouldDispatchToPlatform()
    {
        var adapter = new TestProvider();
        IResourceManagerProvider provider = adapter;
        var image = new WorkloadResource("jobs") { Properties = new WorkloadResourceProperties { Image = "example.com/jobs:1" } };
        var project = new WorkloadResource("worker") { Properties = new WorkloadResourceProperties { Program = new ProgramInfo { ProjectPath = "Worker/Worker.csproj" } } };
        using var cancellation = new CancellationTokenSource();

        provider.Category.ShouldBe(ResourceCategory.Workload);
        await provider.PlanAsync(image, cancellation.Token);
        adapter.Workload.ShouldBeSameAs(image);
        adapter.CancellationToken.ShouldBe(cancellation.Token);

        await provider.PlanAsync(project, cancellation.Token);
        adapter.Workload.ShouldBeSameAs(project);
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - Plan: Should refuse a resource outside the workload contract")]
    public void PlanAsync_OtherResource_ShouldRefuse()
    {
        IResourceManagerProvider provider = new TestProvider();
        var other = new OtherResource();

        Should.Throw<ArgumentException>(() => { _ = provider.PlanAsync(other); });
    }

    [Fact(DisplayName = "Cohesion Test [Workloads] - ReleaseAsync: Should confirm an absent workload on every retry")]
    public async Task ReleaseAsync_WithAbsentWorkload_ShouldSucceedOnEveryRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using var platform = new InProcessPlatform(new Dictionary<string, Func<string?, string[], Task<int>>>(), root);
        var provider = platform.Providers.OfType<WorkloadResourceProvider>().Single();
        var resource = new WorkloadResource("missing")
        {
            Properties = new WorkloadResourceProperties { Program = new ProgramInfo { ProjectPath = "worker.csproj" } }
        };
        var context = new ProviderResourceOperationContext
        {
            Address = new ResourceAddress(new TenantId("contoso"), resource.Id),
            Resource = resource,
            Plan = new ProviderResourcePlan(),
            Outputs = new Dictionary<ResourceOutputReference, string>()
        };

        (await provider.ReleaseAsync(context)).ShouldBeTrue();
        (await provider.ReleaseAsync(context)).ShouldBeTrue();
        Directory.Exists(root).ShouldBeFalse();
    }

    private sealed class TestProvider : WorkloadResourceProvider
    {
        public WorkloadResource? Workload { get; private set; }
        public CancellationToken CancellationToken { get; private set; }

        protected override Task<ProviderResourcePlan> PlanAsync(WorkloadResource workload, CancellationToken cancellationToken)
        {
            Workload = workload;
            CancellationToken = cancellationToken;
            return Task.FromResult(new ProviderResourcePlan());
        }

        public override ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public override ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class OtherResource : Resource
    {
        internal OtherResource() : base("other", new("Test.Workloads", "other"))
        {
        }
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.Workloads.ResourceManager;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Workloads.ResourceManager.Tests;

public sealed class WorkloadResourceProviderTests
{
    [Fact(DisplayName = "Cohesion Test [Workloads] - Plan: Should dispatch image and project resources to the platform")]
    public async Task PlanAsync_Workload_ShouldDispatchToPlatform()
    {
        var adapter = new TestProvider();
        IResourceManagerProvider provider = adapter;
        var image = new WorkloadResource("jobs") { Properties = { Image = "example.com/jobs:1" } };
        var project = new WorkloadResource("worker") { Properties = { Program = new ProgramInfo { ProjectPath = "Worker/Worker.csproj" } } };
        using var cancellation = new CancellationTokenSource();

        provider.Category.ShouldBe(WorkloadResourceTypes.Workloads);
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

    private sealed class TestProvider : WorkloadResourceProvider
    {
        public WorkloadResource? Workload { get; private set; }
        public CancellationToken CancellationToken { get; private set; }

        protected override Task<ResourcePlan> PlanAsync(WorkloadResource workload, CancellationToken cancellationToken)
        {
            Workload = workload;
            CancellationToken = cancellationToken;
            return Task.FromResult(new ResourcePlan());
        }

        public override ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public override ValueTask<bool> ReleaseAsync(ResourceOperationContext context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class OtherResource : Resource
    {
        public override ResourceName Name { get; } = "other";

        public override ResourceCategory Category { get; } = new("Test.Workloads", "other");
    }
}

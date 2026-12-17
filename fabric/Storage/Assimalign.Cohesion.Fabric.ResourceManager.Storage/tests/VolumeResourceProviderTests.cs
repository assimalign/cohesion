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
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Storage.Tests;

/// <summary>
/// Verifies that the base volume provider serves the volume category and hands a platform only volumes.
/// </summary>
public sealed class VolumeResourceProviderTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Plan: Should dispatch a volume to the platform")]
    public async Task PlanAsync_Volume_ShouldDispatchToPlatform()
    {
        // Arrange
        var adapter = new TestProvider();
        IResourceManagerProvider provider = adapter;
        var volume = new VolumeResource("data") { Properties = new VolumeResourceProperties { CapacityBytes = 10L << 30 } };
        using var cancellation = new CancellationTokenSource();

        // Act
        await provider.PlanAsync(volume, cancellation.Token);

        // Assert
        provider.Category.ShouldBe(ResourceCategory.StorageVolume);
        adapter.Volume.ShouldBeSameAs(volume);
        adapter.CancellationToken.ShouldBe(cancellation.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Plan: Should refuse a resource that is not a volume")]
    public void PlanAsync_OtherResource_ShouldRefuse()
    {
        // Arrange
        IResourceManagerProvider provider = new TestProvider();
        var other = new OtherResource();

        // Act
        var exception = Should.Throw<ArgumentException>(() => { _ = provider.PlanAsync(other, CancellationToken.None); });

        // Assert
        exception.ParamName.ShouldBe("resource");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - ReleaseAsync: Should confirm an absent volume on every retry")]
    public async Task ReleaseAsync_WithAbsentVolume_ShouldSucceedOnEveryRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using var platform = new InProcessPlatform(new Dictionary<string, Func<string?, string[], Task<int>>>(), root);
        var provider = platform.Providers.OfType<VolumeResourceProvider>().Single();
        var resource = new VolumeResource("missing")
        {
            Properties = new VolumeResourceProperties { CapacityBytes = 1024, Reclaim = VolumeReclaim.Delete }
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

    private sealed class TestProvider : VolumeResourceProvider
    {
        public VolumeResource? Volume { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        protected override Task<ProviderResourcePlan> PlanAsync(VolumeResource volume, CancellationToken cancellationToken)
        {
            Volume = volume;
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
        internal OtherResource() : base("other", new("test", "other"))
        {
        }
    }
}

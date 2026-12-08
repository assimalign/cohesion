using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;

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
        var volume = new VolumeResource("data") { Properties = { CapacityBytes = 10L << 30 } };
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

    private sealed class TestProvider : VolumeResourceProvider
    {
        public VolumeResource? Volume { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        protected override Task<ResourcePlan> PlanAsync(VolumeResource volume, CancellationToken cancellationToken)
        {
            Volume = volume;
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

        public override ResourceCategory Category { get; } = new("test", "other");
    }
}

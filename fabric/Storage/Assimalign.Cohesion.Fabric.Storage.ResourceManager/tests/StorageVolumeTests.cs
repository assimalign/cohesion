using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceManager.Tests;

/// <summary>
/// Verifies that declaring a volume preserves its typed desired state.
/// </summary>
public sealed class StorageVolumeTests
{
    [Theory(DisplayName = "Cohesion Test [Storage] - AddVolume: Should preserve the access mode and reclaim policy")]
    [InlineData(VolumeAccessMode.ReadWriteOnce)]
    [InlineData(VolumeAccessMode.ReadWriteMany)]
    public void AddVolume_WithConfiguration_ShouldPreserveSpec(VolumeAccessMode accessMode)
    {
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "app"));
        var configured = false;

        builder.Storage.AddVolume("data", "10Gi", volume =>
        {
            configured = true;
            volume.AccessMode = accessMode;
            volume.Reclaim = VolumeReclaim.Retain;
        });
        configured.ShouldBeFalse();

        var entry = Assert.Single(builder.Build().Definitions);
        configured.ShouldBeTrue();
        var volume = entry.Resource.ShouldBeOfType<VolumeResource>();
        volume.Id.ShouldBe(VolumeResource.GetId("data"));
        volume.Properties.CapacityBytes.ShouldBe(10L << 30);
        volume.Properties.AccessMode.ShouldBe(accessMode);
        volume.Properties.Reclaim.ShouldBe(VolumeReclaim.Retain);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - AddVolume: Should accept a target-typed declaration")]
    public void AddVolume_WithInitializer_ShouldPreserveCapacity()
    {
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "app"));

        builder.Storage.AddVolume("data", new() { Size = "10Gi" });

        var entry = Assert.Single(builder.Build().Definitions);
        var volume = entry.Resource.ShouldBeOfType<VolumeResource>();
        volume.Properties.CapacityBytes.ShouldBe(10L << 30);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - VolumeSize: Should refuse invalid or unrepresentable sizes")]
    [InlineData("0Mi")]
    [InlineData("10GB")]
    [InlineData("10\0Gi")]
    [InlineData("8388608Ti")]
    public void ImplicitConversion_InvalidSize_ShouldThrow(string capacity)
    {
        Should.Throw<ArgumentException>(() => (VolumeSize)capacity);
    }
}

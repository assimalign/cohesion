using System;

using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Storage.Tests;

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
        // Arrange
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "app"));
        var configured = false;
        builder.Storage.AddVolume("data", "10Gi", (_, volume) =>
        {
            configured = true;
            volume.Properties.AccessMode = accessMode;
            volume.Properties.Reclaim = VolumeReclaim.Retain;
        });
        var configuredBeforeBuild = configured;

        // Act
        var definitions = builder.Build().Definitions;

        // Assert
        configuredBeforeBuild.ShouldBeFalse();
        configured.ShouldBeTrue();
        var volume = definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<VolumeResource>();
        volume.Id.ShouldBe(ResourceId.GetStorageVolumeId("data"));
        volume.Properties.CapacityBytes.ShouldBe(10L << 30);
        volume.Properties.AccessMode.ShouldBe(accessMode);
        volume.Properties.Reclaim.ShouldBe(VolumeReclaim.Retain);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - AddVolume: Should accept a volume created from the model context")]
    public void AddVolume_WithInitializer_ShouldPreserveCapacity()
    {
        // Arrange
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "app"));
        builder.Storage.AddVolume(_ => new VolumeResource("data") { Properties = { CapacityBytes = ((VolumeSize)"10Gi").Bytes } });

        // Act
        var definitions = builder.Build().Definitions;

        // Assert
        var volume = definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<VolumeResource>();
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

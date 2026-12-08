using Assimalign.Cohesion.Fabric.Storage.ResourceModel;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Storage.Tests;

public sealed class StorageResourceExtensionsTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - ResourceCategory: Should name the volume category cohesion.storage/volume")]
    public void StorageVolume_ShouldBeTheVolumeCategory()
    {
        // Act
        var category = ResourceCategory.StorageVolume;

        // Assert
        category.Namespace.ShouldBe("cohesion.storage");
        category.Type.ShouldBe("volume");
        category.ShouldBe(ResourceCategory.StorageVolume);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - ResourceId: Should give a volume the ID its resource carries")]
    public void GetStorageVolumeId_ShouldMatchTheResource()
    {
        // Arrange
        var volume = new VolumeResource("data");

        // Act
        var id = ResourceId.GetStorageVolumeId("data");

        // Assert
        id.ShouldBe(volume.Id);
        id.Name.ShouldBe(new ResourceName("data"));
        id.Category.ShouldBe(ResourceCategory.StorageVolume);
    }
}

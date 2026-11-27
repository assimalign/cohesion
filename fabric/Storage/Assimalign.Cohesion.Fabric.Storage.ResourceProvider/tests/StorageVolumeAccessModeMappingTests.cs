using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Providers.Internal;

using Shouldly;
using Xunit;

using StoredVolumeAccessMode = Assimalign.Cohesion.Fabric.Storage.ResourceModel.VolumeAccessMode;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceProvider.Tests;

/// <summary>
/// Verifies the volume access mode vocabulary at the provider boundary.
/// </summary>
public sealed class StorageVolumeAccessModeMappingTests
{
    /// <summary>
    /// Verifies that the two enums declare the same names and that each name maps to itself.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - ToStored: Should map every volume access mode by name")]
    public void ToStored_ForDeclaredAccessMode_ShouldMapEveryMemberByName()
    {
        // Arrange
        var authorNames = Enum.GetNames<VolumeAccessMode>();
        var storedNames = Enum.GetNames<StoredVolumeAccessMode>();

        // Act
        var mappedNames = Array.ConvertAll(authorNames, name =>
            StorageVolumeAccessModeMapping.ToStored(Enum.Parse<VolumeAccessMode>(name)).ToString());

        // Assert
        mappedNames.ShouldBe(authorNames);
        Array.Sort(authorNames, StringComparer.Ordinal);
        Array.Sort(storedNames, StringComparer.Ordinal);
        storedNames.ShouldBe(authorNames);
    }
}

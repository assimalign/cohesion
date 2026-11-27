using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Providers.Internal;

using Shouldly;
using Xunit;

using StoredExposureVisibility = Assimalign.Cohesion.Fabric.Networking.ResourceModel.ExposureVisibility;

namespace Assimalign.Cohesion.Fabric.Networking.ResourceProvider.Tests;

/// <summary>
/// Verifies the exposure visibility vocabulary at the provider boundary.
/// </summary>
public sealed class NetworkingExposureVisibilityMappingTests
{
    /// <summary>
    /// Verifies that the two enums declare the same names and that each name maps to itself.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Networking] - ToStored: Should map every exposure visibility by name")]
    public void ToStored_ForDeclaredVisibility_ShouldMapEveryMemberByName()
    {
        // Arrange
        var authorNames = Enum.GetNames<ExposureVisibility>();
        var storedNames = Enum.GetNames<StoredExposureVisibility>();

        // Act
        var mappedNames = Array.ConvertAll(authorNames, name =>
            NetworkingExposureVisibilityMapping.ToStored(Enum.Parse<ExposureVisibility>(name)).ToString());

        // Assert
        mappedNames.ShouldBe(authorNames);
        Array.Sort(authorNames, StringComparer.Ordinal);
        Array.Sort(storedNames, StringComparer.Ordinal);
        storedNames.ShouldBe(authorNames);
    }
}

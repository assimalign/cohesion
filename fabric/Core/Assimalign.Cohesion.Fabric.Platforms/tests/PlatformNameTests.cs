using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Platforms.Tests;

/// <summary>
/// Verifies that a platform name compares without regard to case.
/// </summary>
public sealed class PlatformNameTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - PlatformName: Should equal a name that differs only by case")]
    public void Equals_NameThatDiffersByCase_ShouldBeEqual()
    {
        // Arrange
        PlatformName lower = "kubernetes";
        PlatformName mixed = "Kubernetes";

        // Act
        var equal = lower.Equals(mixed);

        // Assert
        equal.ShouldBeTrue();
        (lower == mixed).ShouldBeTrue();
        (lower != mixed).ShouldBeFalse();
        lower.GetHashCode().ShouldBe(mixed.GetHashCode());
        lower.CompareTo(mixed).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - PlatformName: Should not equal another platform's name")]
    public void Equals_OtherName_ShouldNotBeEqual()
    {
        // Arrange
        PlatformName kubernetes = "kubernetes";
        PlatformName docker = "docker";

        // Act
        var equal = kubernetes.Equals(docker);

        // Assert
        equal.ShouldBeFalse();
        (kubernetes != docker).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - PlatformName: Should keep the text it was created from")]
    public void Value_FromText_ShouldKeepText()
    {
        // Arrange
        const string text = "Kubernetes";

        // Act
        PlatformName name = text;
        string converted = name;

        // Assert
        name.Value.ShouldBe(text);
        converted.ShouldBe(text);
        name.ToString().ShouldBe(text);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - PlatformName: Should have no value by default")]
    public void Value_Default_ShouldBeNull()
    {
        // Arrange
        PlatformName name = default;

        // Act
        var text = name.ToString();

        // Assert
        name.Value.ShouldBeNull();
        text.ShouldBeEmpty();
        name.GetHashCode().ShouldBe(0);
    }
}

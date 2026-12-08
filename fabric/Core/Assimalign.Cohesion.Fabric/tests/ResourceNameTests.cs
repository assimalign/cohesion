using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceNameTests
{
    [Theory(DisplayName = "Cohesion Test [Fabric] - Name: Should accept a name that follows the rule")]
    [InlineData("a")]
    [InlineData("storefront")]
    [InlineData("step-remote")]
    [InlineData("app2")]
    public void Constructor_WithValidName_ShouldKeepValue(string value)
    {
        // Act
        var tenant = new TenantName(value);
        var application = new ApplicationName(value);
        var resource = new ResourceName(value);

        // Assert
        tenant.Value.ShouldBe(value);
        application.Value.ShouldBe(value);
        resource.Value.ShouldBe(value);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Name: Should accept 63 characters")]
    public void Constructor_WithMaximumLength_ShouldKeepValue()
    {
        // Arrange
        var value = new string('a', 63);

        // Act
        var name = new ResourceName(value);

        // Assert
        name.Value.ShouldBe(value);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - Name: Should refuse a name that breaks the rule")]
    [InlineData("Storefront")]
    [InlineData("store_front")]
    [InlineData("storefront-")]
    [InlineData("1storefront")]
    [InlineData("-storefront")]
    [InlineData("store.front")]
    public void Constructor_WithInvalidName_ShouldThrowFormatException(string value)
    {
        // Act & Assert
        Should.Throw<FormatException>(() => new TenantName(value));
        Should.Throw<FormatException>(() => new ApplicationName(value));
        Should.Throw<FormatException>(() => new ResourceName(value));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Name: Should refuse 64 characters")]
    public void Constructor_WithTooLongName_ShouldThrowFormatException()
    {
        // Arrange
        var value = new string('a', 64);

        // Act & Assert
        Should.Throw<FormatException>(() => new ResourceName(value));
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - Name: Should refuse an empty or blank name as an argument")]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_WithBlankName_ShouldThrowArgumentException(string value)
    {
        // Act & Assert
        Should.Throw<ArgumentException>(() => new TenantName(value));
        Should.Throw<ArgumentException>(() => new ApplicationName(value));
        Should.Throw<ArgumentException>(() => new ResourceName(value));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Name: Should refuse a null name")]
    public void Constructor_WithNullName_ShouldThrowArgumentNullException()
    {
        // Act & Assert
        Should.Throw<ArgumentNullException>(() => new ResourceName(null!));
    }
}

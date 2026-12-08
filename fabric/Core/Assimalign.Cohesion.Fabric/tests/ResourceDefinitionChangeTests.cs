using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceDefinitionChangeTests
{
    private static readonly ResourceId _prerequisite = new TestResource("storage").Id;

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: A plain definition should list nothing and refuse any property")]
    public void WithChanges_OnPlainDefinition_ShouldThrowNotWritable()
    {
        // Arrange
        var resource = CreateResource();
        var definition = new ResourceDefinition(resource, [_prerequisite]);

        // Act
        Action change = () => definition.WithChanges([new ResourcePropertyChange("label", "new")]);

        // Assert
        definition.Writable.ShouldBeEmpty();
        change.ShouldThrow<InvalidOperationException>().Message.ShouldContain("is not writable");
        resource.Properties.Label.ShouldBe("old");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: Should return the package definition for a changed copy")]
    public void WithChanges_WithListedProperty_ShouldReturnChangedCopy()
    {
        // Arrange
        var resource = CreateResource();
        resource.Metadata["owner"] = "payments";
        var definition = new ChangeableTestDefinition(resource, [_prerequisite]);

        // Act
        var changed = definition.WithChanges([new ResourcePropertyChange("label", "new")]);

        // Assert
        var typed = changed.ShouldBeOfType<ChangeableTestDefinition>();
        typed.DependsOn.ShouldBe([_prerequisite]);
        typed.Resource.ShouldNotBeSameAs(resource);
        typed.Resource.Id.ShouldBe(resource.Id);
        typed.Resource.Properties.ShouldNotBeSameAs(resource.Properties);
        typed.Resource.Properties.Label.ShouldBe("new");
        typed.Resource.Properties.Owner.ShouldBe("team");
        resource.Properties.Label.ShouldBe("old");
        typed.Resource.Metadata["owner"].ShouldBe("payments");
        typed.Resource.Metadata["owner"] = "billing";
        resource.Metadata["owner"].ShouldBe("payments");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: Should refuse a resource that does not allow state change")]
    public void WithChanges_WhenStateChangeNotAllowed_ShouldThrow()
    {
        // Arrange
        var resource = CreateResource();
        resource.AllowStateChange = false;
        var definition = new ChangeableTestDefinition(resource, []);

        // Act
        Action change = () => definition.WithChanges([new ResourcePropertyChange("label", "new")]);

        // Assert
        change.ShouldThrow<InvalidOperationException>().Message.ShouldContain("does not allow state change");
        resource.Properties.Label.ShouldBe("old");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: Should refuse a property named twice")]
    public void WithChanges_WithRepeatedProperty_ShouldThrow()
    {
        // Arrange
        var resource = CreateResource();
        var definition = new ChangeableTestDefinition(resource, []);

        // Act
        Action change = () => definition.WithChanges(
            [new ResourcePropertyChange("label", "new"), new ResourcePropertyChange("label", "newer")]);

        // Assert
        change.ShouldThrow<InvalidOperationException>().Message.ShouldContain("named more than once");
        resource.Properties.Label.ShouldBe("old");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: Should refuse a null value or a value of the wrong type")]
    public void WithChanges_WithInvalidValue_ShouldThrowArgumentException()
    {
        // Arrange
        var resource = CreateResource();
        var definition = new ChangeableTestDefinition(resource, []);

        // Act
        Action withNull = () => definition.WithChanges([new ResourcePropertyChange("label", null)]);
        Action withWrongType = () => definition.WithChanges([new ResourcePropertyChange("label", 42)]);

        // Assert
        withNull.ShouldThrow<ArgumentException>().Message.ShouldContain("must be a 'String'");
        withWrongType.ShouldThrow<ArgumentException>().Message.ShouldContain("must be a 'String'");
        resource.Properties.Label.ShouldBe("old");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: Should refuse an empty change")]
    public void WithChanges_WithNoChanges_ShouldThrowArgumentException()
    {
        // Arrange
        var definition = new ChangeableTestDefinition(CreateResource(), []);

        // Act
        Action change = () => definition.WithChanges([]);

        // Assert
        change.ShouldThrow<ArgumentException>().Message.ShouldContain("at least one property");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - WithChanges: Should refuse an unlisted property beside a listed one")]
    public void WithChanges_WithUnlistedPropertyBesideListed_ShouldThrowAndLeaveOriginal()
    {
        // Arrange
        var resource = CreateResource();
        var definition = new ChangeableTestDefinition(resource, []);

        // Act
        Action change = () => definition.WithChanges(
            [new ResourcePropertyChange("label", "new"), new ResourcePropertyChange("owner", "other")]);

        // Assert
        change.ShouldThrow<InvalidOperationException>().Message.ShouldContain("'owner'");
        resource.Properties.Label.ShouldBe("old");
        resource.Properties.Owner.ShouldBe("team");
    }

    private static ChangeableTestResource CreateResource()
    {
        var resource = new ChangeableTestResource("settings");
        resource.Properties.Label = "old";
        resource.Properties.Owner = "team";
        return resource;
    }
}

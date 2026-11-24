using System;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public class FabricPlatformRegistrationTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricPlatformRegistration: Should record what the platform registers")]
    public void Create_Platform_ShouldRecordRegistrations()
    {
        // Arrange
        var platform = new TestPlatform(builder => builder
            .AddFaultClassifier(new TestFaultClassifier())
            .AddExtension(new TestExtension("test", "Cohesion.Workloads/workloads"))
            .AddResourceType(new TestResourceProvider("Test.Core/manifests")));

        // Act
        var registration = FabricPlatformRegistration.Create(platform);

        // Assert
        registration.Name.ShouldBe(new PlatformName("test"));
        registration.FaultClassifiers.Count.ShouldBe(1);
        registration.Extensions.Count.ShouldBe(1);
        registration.Extensions[0].HubType.ShouldBe(typeof(TestHub));
        registration.ResourceProviders.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Create: Should register and find drivers by resource type")]
    public void Create_RequiredDriverTypes_ShouldRegisterDrivers()
    {
        // Arrange
        var firstType = new ResourceTypeName("Cohesion.Test/first");
        var secondType = new ResourceTypeName("Cohesion.Test/second");
        var firstDriver = new TestDriver(firstType);
        var secondDriver = new TestDriver(secondType);
        var platform = new TestPlatform(builder => builder
            .AddDriver<ITestDriver>(firstDriver)
            .AddDriver<IAlternateTestDriver>(secondDriver));

        // Act
        var registration = FabricPlatformRegistration.Create(platform, [firstType, secondType]);

        // Assert
        registration.TryGetDriver(firstType, out var first).ShouldBeTrue();
        first.ShouldBeSameAs(firstDriver);
        registration.TryGetDriver(secondType, out var second).ShouldBeTrue();
        second.ShouldBeSameAs(secondDriver);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - TryGetDriver: Should return false for an unregistered resource type")]
    public void TryGetDriver_UnregisteredResourceType_ShouldReturnFalse()
    {
        // Arrange
        var registration = FabricPlatformRegistration.Create(new TestPlatform(_ => { }));

        // Act
        var found = registration.TryGetDriver(new ResourceTypeName("Cohesion.Test/first"), out var driver);

        // Assert
        found.ShouldBeFalse();
        driver.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Create: Should refuse two driver contracts for the same resource type")]
    public void Create_DuplicateDriverResourceType_ShouldThrow()
    {
        // Arrange
        var resourceType = new ResourceTypeName("Cohesion.Test/first");
        var platform = new TestPlatform(builder => builder
            .AddDriver<ITestDriver>(new TestDriver(resourceType))
            .AddDriver<IAlternateTestDriver>(new TestDriver(resourceType)));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform)).Message
            .ShouldBe("The platform 'test' registers a driver for resource type 'Cohesion.Test/first' more than once.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Create: Should refuse the same driver contract for two resource types")]
    public void Create_DuplicateDriverContract_ShouldThrow()
    {
        // Arrange
        var platform = new TestPlatform(builder => builder
            .AddDriver<ITestDriver>(new TestDriver(new ResourceTypeName("Cohesion.Test/first")))
            .AddDriver<ITestDriver>(new TestDriver(new ResourceTypeName("Cohesion.Test/second"))));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform)).Message
            .ShouldBe($"The platform 'test' already registered driver contract '{typeof(ITestDriver)}' and cannot register it for resource type 'Cohesion.Test/second'.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Create: Should refuse a driver without a resource type")]
    public void Create_DriverWithoutResourceType_ShouldThrow()
    {
        // Arrange
        var platform = new TestPlatform(builder => builder.AddDriver<ITestDriver>(new TestDriver(default)));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform)).Message
            .ShouldBe($"The platform 'test' registers driver contract '{typeof(ITestDriver)}' without a resource type.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Create: Should refuse a required resource type without a driver")]
    public void Create_RequiredResourceTypeWithoutDriver_ShouldThrow()
    {
        // Arrange
        var resourceType = new ResourceTypeName("Cohesion.Test/first");
        var platform = new TestPlatform(builder => builder.AddExtension(new TestExtension("test", "Cohesion.Test/first")));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform, [resourceType])).Message
            .ShouldBe("The platform 'test' has no driver for required resource type 'Cohesion.Test/first'.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricPlatformRegistration: Should refuse a resource type registered twice")]
    public void Create_DuplicateResourceType_ShouldThrow()
    {
        // Arrange
        var platform = new TestPlatform(builder => builder
            .AddResourceType(new TestResourceProvider("Test.Core/manifests"))
            .AddResourceType(new TestResourceProvider("Test.Core/manifests")));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform)).Message.ShouldContain("Test.Core/manifests");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricPlatformRegistration: Should refuse another platform's extension")]
    public void Create_ForeignExtension_ShouldThrow()
    {
        // Arrange
        var platform = new TestPlatform(builder => builder.AddExtension(new TestExtension("other", "Cohesion.Workloads/workloads")));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricPlatformRegistration: Should refuse a registration after configuration")]
    public void Builder_AfterConfiguration_ShouldThrow()
    {
        // Arrange
        IFabricPlatformBuilder? kept = null;
        var platform = new TestPlatform(builder => kept = builder);
        FabricPlatformRegistration.Create(platform);

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => kept!.AddFaultClassifier(new TestFaultClassifier()));
        Should.Throw<InvalidOperationException>(() => kept!.AddDriver<ITestDriver>(new TestDriver(new ResourceTypeName("Cohesion.Test/first"))));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricPlatformRegistration: Should refuse a platform without a name")]
    public void Create_DefaultName_ShouldThrow()
    {
        // Arrange
        var platform = new TestPlatform(_ => { }, name: null);

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => FabricPlatformRegistration.Create(platform));
    }
}

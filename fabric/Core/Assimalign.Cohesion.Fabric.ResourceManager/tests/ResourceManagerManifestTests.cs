using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Tests;

public sealed class ResourceManagerManifestTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager] - Create: Should apply the reference before its owner")]
    public void Create_WithReferenceFirstBinding_ShouldApplyReferenceFirst()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new TestBinding(reference, ResourceBindingOrder.ReferenceFirst));
        var model = CreateBuilder().AddResource(owner).Build();

        // Act
        var manifest = ResourceManagerManifest.Create(model);

        // Assert
        manifest.ApplyOrder.ShouldBe([reference, owner]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager] - Create: Should apply the owner before its reference")]
    public void Create_WithOwnerFirstBinding_ShouldApplyOwnerFirst()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new TestBinding(reference, ResourceBindingOrder.OwnerFirst));
        var model = CreateBuilder().AddResource(reference).AddResource(owner).Build();

        // Act
        var manifest = ResourceManagerManifest.Create(model);

        // Assert
        manifest.ApplyOrder.ShouldBe([owner, reference]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager] - Create: Should refuse cycles")]
    public void Create_WithCyclicBindings_ShouldRefuseModel()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new TestBinding(reference, ResourceBindingOrder.ReferenceFirst));
        reference.Bind(new TestBinding(owner, ResourceBindingOrder.ReferenceFirst));
        var model = CreateBuilder().AddResource(owner).Build();

        // Act
        var exception = Should.Throw<ArgumentException>(() => ResourceManagerManifest.Create(model));

        // Assert
        exception.Message.ShouldContain("dependency cycle");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager] - Create: Should refuse an absent dependency endpoint")]
    public void Create_WithMissingEndpoint_ShouldRefuseModel()
    {
        // Arrange
        var resource = new TestResource("resource");
        var missing = new ResourceId("missing", resource.Category);
        var model = new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("application"),
            [new ResourceModelEntry(resource, [missing])]);

        // Act
        var exception = Should.Throw<ArgumentException>(() => ResourceManagerManifest.Create(model));

        // Assert
        exception.Message.ShouldContain(resource.Id.Value);
        exception.Message.ShouldContain(missing.Value);
    }

    private static ResourceModelBuilder CreateBuilder() => new(new TenantInfo("tenant"), new ApplicationInfo("application"));
}

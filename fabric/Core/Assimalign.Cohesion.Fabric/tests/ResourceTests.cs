using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Properties: Should expose the same optional properties on the base and typed resource")]
    public void Properties_ShouldShareTypedState()
    {
        var resource = new TypedResource("typed");
        resource.Properties.ShouldBeNull();
        ((Resource)resource).Properties.ShouldBeNull();
        var properties = new TestProperties();
        resource.Properties = properties;
        ((Resource)resource).Properties.ShouldBeSameAs(properties);
        resource.Properties = null;
        ((Resource)resource).Properties.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Id: Should retain the name and category supplied at construction")]
    public void Id_ShouldIdentifyTheResource()
    {
        var resource = new TestResource("counted");
        resource.Id.ShouldBe(new ResourceId("counted", TestResource.TestCategory));
        resource.Name.ShouldBe(resource.Id.Name);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - GetResourceOfType: Should return matching resources in declaration order")]
    public void GetResourceOfType_WithMixedEntries_ShouldReturnMatchingResources()
    {
        // Arrange
        var first = new TypedResource("first");
        var second = new TypedResource("second");
        var model = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "application"))
            .AddResource(first)
            .AddResource(new TestResource("other"))
            .AddResource(second)
            .Build();

        // Act
        var resources = model.GetResourceOfType<TypedResource>().ToArray();

        // Assert
        resources.ShouldBe([first, second]);
    }

    private sealed class TypedResource(ResourceName name) : Resource<TestProperties>(name, TestResource.TestCategory);

    private sealed class TestProperties : ResourceProperties;
}

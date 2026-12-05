using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Properties: Should refuse a read before assignment")]
    public void Properties_BeforeAssignment_ShouldThrow()
    {
        var resource = new TypedResource("typed");

        Should.Throw<InvalidOperationException>(() => resource.Properties);
        ((IResource)resource).Properties.ShouldBeNull();
        ((IResource)new TestResource("untyped")).Properties.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Properties: Should refuse a null assignment")]
    public void Properties_WithNullAssignment_ShouldPreserveProperties()
    {
        // Arrange
        var properties = new TestProperties();
        var resource = new TypedResource("typed") { Properties = properties };

        // Act
        Should.Throw<ArgumentNullException>(() => resource.Properties = null!);

        // Assert
        resource.Properties.ShouldBeSameAs(properties);
        ((IResource)resource).Properties.ShouldBeSameAs(properties);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Id: Should derive the local identifier from the current name and category")]
    public void Id_WhenRead_ShouldDeriveFromNameAndCategory()
    {
        // Arrange
        var resource = new CountingResource();

        // Act
        var first = resource.Id;
        var second = resource.Id;

        // Assert
        first.ShouldBe(new ResourceId("counted", TestResource.TestCategory));
        second.ShouldBe(first);
        resource.NameReads.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - GetResourceOfType: Should return matching resources in declaration order")]
    public void GetResourceOfType_WithMixedEntries_ShouldReturnMatchingResources()
    {
        // Arrange
        var first = new TypedResource("first");
        var second = new TypedResource("second");
        var model = new ResourceModelBuilder(new TenantInfo("tenant"), new ApplicationInfo("application"))
            .AddResource(first)
            .AddResource(new TestResource("other"))
            .AddResource(second)
            .Build();

        // Act
        var resources = model.GetResourceOfType<TypedResource>().ToArray();

        // Assert
        resources.ShouldBe([first, second]);
    }

    private sealed class TypedResource : Resource<TestProperties>
    {
        internal TypedResource(ResourceName name)
        {
            Name = name;
        }

        public override ResourceName Name { get; }
        public override ResourceCategory Category => TestResource.TestCategory;
    }

    private sealed class CountingResource : Resource
    {
        internal int NameReads { get; private set; }

        public override ResourceName Name
        {
            get
            {
                NameReads++;
                return "counted";
            }
        }

        public override ResourceCategory Category => TestResource.TestCategory;
    }

    private sealed class TestProperties : ResourceProperties;
}

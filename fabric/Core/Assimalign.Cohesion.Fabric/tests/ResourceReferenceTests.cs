using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceReferenceTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceReference: Should equal a reference with the same ID")]
    public void Equals_WithSameId_ShouldBeEqual()
    {
        // Arrange
        var resource = new TestResource("storage");
        ResourceReference<TestResource> fromResource = resource;

        // Assert
        fromResource.ShouldBe(new ResourceReference<TestResource>(resource.Id));
        fromResource.ShouldNotBe(new ResourceReference<TestResource>(new TestResource("other").Id));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceReference: Should refuse a null resource")]
    public void Conversion_WithNullResource_ShouldThrowArgumentNullException()
    {
        // Arrange
        TestResource resource = null!;

        // Act & Assert
        Should.Throw<ArgumentNullException>(() => { ResourceReference<TestResource> reference = resource; });
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should return the referenced resource and record it")]
    public void Require_WithReference_ShouldReturnTypedResourceAndRecordDependency()
    {
        // Arrange
        var storage = new TestResource("storage");
        var service = new TestResource("service");
        var reference = new ResourceReference<TestResource>(storage.Id);
        TestResource? required = null;
        var builder = CreateBuilder().AddResource(storage).AddResource(context =>
        {
            required = context.Require(reference);
            return service;
        });

        // Act
        var model = builder.Build();

        // Assert
        required.ShouldBeSameAs(storage);
        model.Definitions[0].Resource.DependsOn.ShouldBeEmpty();
        model.Definitions[1].Resource.DependsOn.ShouldBe([storage.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should refuse a reference to a resource declared later")]
    public void Require_BeforeDeclaration_ShouldThrowKeyNotFoundException()
    {
        // Arrange
        var storage = new TestResource("storage");
        var reference = new ResourceReference<TestResource>(storage.Id);
        var builder = CreateBuilder()
            .AddResource(context =>
            {
                context.Require(reference);
                return new TestResource("service");
            })
            .AddResource(storage);

        // Act & Assert
        Should.Throw<KeyNotFoundException>(() => builder.Build());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should refuse a reference to a resource of another type")]
    public void Require_WithOtherResourceType_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var storage = new TestResource("storage");
        var reference = new ResourceReference<DefinedTestResource>(storage.Id);
        var builder = CreateBuilder().AddResource(storage).AddResource(context =>
        {
            context.Require(reference);
            return new TestResource("service");
        });

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.Build());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should refuse a default reference")]
    public void Require_WithDefaultReference_ShouldThrowArgumentException()
    {
        // Arrange
        var builder = CreateBuilder().AddResource(context =>
        {
            context.Require(default(ResourceReference<TestResource>));
            return new TestResource("service");
        });

        // Act & Assert
        Should.Throw<ArgumentException>(() => builder.Build());
    }

    private static ResourceModelBuilder CreateBuilder() => new(new ApplicationId(new TenantId("tenant"), "application"));
}

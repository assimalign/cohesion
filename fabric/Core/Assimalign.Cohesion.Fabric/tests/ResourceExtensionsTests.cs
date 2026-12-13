using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceExtensionsTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should return a remote resource and record no prerequisite")]
    public void Require_WithRemoteApplication_ShouldReturnRemoteResource()
    {
        // Arrange
        var shared = new TestResource("shared");
        var service = new TestResource("service");
        TestResource? required = null;
        var builder = CreateBuilder().AddRemoteModel(CreateRemoteModel(shared)).AddResource(context =>
        {
            required = context.Require<TestResource>("tenant", "remote", shared.Id);
            return service;
        });

        // Act
        var model = builder.Build();

        // Assert
        required.ShouldBeSameAs(shared);
        model.Definitions.ShouldHaveSingleItem().Resource.DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should treat the application being built as local")]
    public void Require_WithTheApplicationBeingBuilt_ShouldReturnLocalResourceAndRecordIt()
    {
        // Arrange
        var storage = new TestResource("storage");
        var service = new TestResource("service");
        TestResource? required = null;
        var builder = CreateBuilder().AddResource(storage).AddResource(context =>
        {
            required = context.Require<TestResource>("tenant", "application", storage.Id);
            return service;
        });

        // Act
        var model = builder.Build();

        // Assert
        required.ShouldBeSameAs(storage);
        model.Definitions[1].Resource.DependsOn.ShouldBe([storage.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should name the application whose model was not added")]
    public void Require_WithoutTheRemoteModel_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var shared = new TestResource("shared");
        var builder = CreateBuilder().AddRemoteModel(CreateRemoteModel(shared)).AddResource(context =>
        {
            context.Require<TestResource>("tenant", "unknown", shared.Id);
            return new TestResource("service");
        });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        exception.Message.ShouldBe("No model for scope 'tenants/tenant/applications/unknown' was added to this build.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should name the resource a remote model does not contain")]
    public void Require_WithResourceMissingFromTheRemoteModel_ShouldThrowKeyNotFoundException()
    {
        // Arrange
        var missing = new TestResource("missing");
        var builder = CreateBuilder().AddRemoteModel(CreateRemoteModel(new TestResource("shared"))).AddResource(context =>
        {
            context.Require<TestResource>("tenant", "remote", missing.Id);
            return new TestResource("service");
        });

        // Act
        var exception = Should.Throw<KeyNotFoundException>(() => builder.Build());

        // Assert
        exception.Message.ShouldBe($"Resource '{missing.Id}' is not in the model of 'tenants/tenant/applications/remote'.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Require: Should name the type a remote resource does not have")]
    public void Require_WithRemoteResourceOfAnotherType_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var shared = new TestResource("shared");
        var builder = CreateBuilder().AddRemoteModel(CreateRemoteModel(shared)).AddResource(context =>
        {
            context.Require<DefinedTestResource>("tenant", "remote", shared.Id);
            return new TestResource("service");
        });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        exception.Message.ShouldBe($"Resource '{shared.Id}' is not a DefinedTestResource.");
    }

    private static ResourceModelBuilder CreateBuilder() => new(new ApplicationId(new TenantId("tenant"), "application"));

    private static ResourceModel CreateRemoteModel(TestResource resource)
    {
        return new ResourceModel(new ApplicationId(new TenantId("tenant"), "remote"), [new ResourceDefinition(resource, resource.Id.Category)]);
    }
}

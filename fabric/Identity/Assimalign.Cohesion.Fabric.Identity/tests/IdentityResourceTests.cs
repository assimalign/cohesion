using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Identity.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Identity.Tests;

public sealed class IdentityResourceTests
{
    private static readonly Guid _tenantId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid _otherTenantId = new("33333333-3333-3333-3333-333333333333");
    private static readonly Guid _applicationId = new("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Build_WithAttachedIdentity_ShouldDerivePinnedPrincipalId()
    {
        // Arrange
        var app = new TestAppResource("storefront").WithIdentity();
        var builder = CreateBuilder(_tenantId).AddResource(app);

        // Act
        builder.Build();

        // Assert
        app.TryGetIdentity(out var identity).ShouldBeTrue();
        identity.Id.Value.ShouldBe("cohesion.identity/identity/storefront");
        ((Guid)identity.Properties.IdentityId).ShouldBe(new Guid("a96b1740-4665-5e8d-8ee0-7792305da9cc"));
    }

    [Fact]
    public void Build_InAnotherTenant_ShouldDeriveDifferentPrincipalId()
    {
        // Arrange
        var app = new TestAppResource("storefront").WithIdentity();
        var builder = CreateBuilder(_otherTenantId).AddResource(app);

        // Act
        builder.Build();

        // Assert
        app.TryGetIdentity(out var identity).ShouldBeTrue();
        ((Guid)identity.Properties.IdentityId).ShouldBe(new Guid("a7c4091b-2dba-5f2a-aebb-48a755b9fae1"));
    }

    [Fact]
    public void IdentityId_BeforeBuild_ShouldThrow()
    {
        // Arrange
        var identity = new IdentityResource("storefront");

        // Act
        Action read = () => _ = identity.Properties.IdentityId;

        // Assert
        read.ShouldThrow<InvalidOperationException>();
    }

    [Fact]
    public void WithIdentity_WhenResourceHasIdentity_ShouldRefuseSecondIdentity()
    {
        // Arrange
        var app = new TestAppResource("storefront").WithIdentity();

        // Act
        var attach = () => app.WithIdentity("storefront-operations");

        // Assert
        attach.ShouldThrow<InvalidOperationException>();
        app.Bindings.Count.ShouldBe(1);
    }

    [Fact]
    public void Build_WithRoleAssignmentOnOwner_ShouldApplyIdentityRoleOwnerThenAssignment()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        IdentityResource? identity = null;
        var app = new TestAppResource("storefront").WithIdentity(attached => identity = attached);
        identity!.AddRoleAssignment("storefront-reader", role.Id, app.Id);
        var builder = CreateBuilder(_tenantId).AddResource(app).AddResource(role);

        // Act
        var model = builder.Build();
        var order = model.GetApplyOrder().Select(entry => entry.Resource.Id.Value).ToArray();

        // Assert
        order.ShouldBe([
            "cohesion.identity/identity/storefront",
            "test.app/app/storefront",
            "cohesion.identity/roleDefinition/reader",
            "cohesion.identity/roleAssignment/storefront-reader"]);
        var assignment = model.Entries.Single(entry => entry.Resource is IdentityRoleAssignmentResource);
        assignment.DependsOn.ShouldBe([identity.Id, role.Id], ignoreOrder: true);
    }

    [Fact]
    public void Build_WithRoleAssignment_ShouldRecordGrantProperties()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var scope = new TestAppResource("catalog");
        var builder = CreateBuilder(_tenantId)
            .AddResource(role)
            .AddResource(scope)
            .AddIdentity("worker", (_, identity) => identity.AddRoleAssignment("worker-reader", role.Id, scope.Id));

        // Act
        var model = builder.Build();

        // Assert
        var identity = model.GetResourceOfType<IdentityResource>().Single();
        var assignment = model.GetResourceOfType<IdentityRoleAssignmentResource>().Single();
        assignment.Properties.IdentityId.ShouldBe(identity.Properties.IdentityId);
        assignment.Properties.RoleId.ShouldBe(role.Id);
        assignment.Properties.ScopeId.ShouldBe(scope.Id);
        model.Entries.Single(entry => entry.Resource == assignment).DependsOn.ShouldNotContain(scope.Id);
    }

    [Fact]
    public void Build_WithUndeclaredRole_ShouldRefuseModel()
    {
        // Arrange
        var app = new TestAppResource("storefront").WithIdentity(identity =>
            identity.AddRoleAssignment("storefront-reader", IdentityRoleDefinitionResource.GetId("reader"), "test.app/app/storefront"));
        var builder = CreateBuilder(_tenantId).AddResource(app);

        // Act
        var build = () => builder.Build();

        // Assert
        build.ShouldThrow<Exception>();
    }

    [Fact]
    public void Build_WhenRepeated_ShouldKeepIdsAndEdges()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var app = new TestAppResource("storefront").WithIdentity(identity =>
            identity.AddRoleAssignment("storefront-reader", role.Id, "test.app/app/storefront"));
        var builder = CreateBuilder(_tenantId).AddResource(app).AddResource(role);

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        Describe(second).ShouldBe(Describe(first));
        app.Bindings.Count.ShouldBe(1);
    }

    private static ResourceModelBuilder CreateBuilder(Guid tenantId)
        => new(new TenantInfo("contoso", tenantId), new ApplicationInfo("storefront", _applicationId));

    private static string[] Describe(ResourceModel model)
        => [.. model.Entries.Select(entry => $"{entry.Resource.Id}<-{string.Join(',', entry.DependsOn.Select(id => id.Value).Order())}")];
}

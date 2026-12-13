using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Identity.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Identity.Tests;

public sealed class IdentityResourceTests
{
    private static readonly TenantId _tenantId = new("contoso");
    private static readonly TenantId _otherTenantId = new("fabrikam");

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should derive the pinned principal id of an attached identity")]
    public void Build_WithAttachedIdentity_ShouldDerivePinnedPrincipalId()
    {
        // Arrange
        var app = new TestAppResource("storefront");
        var identity = app.WithIdentity();
        var builder = CreateBuilder(_tenantId).AddResource(app);

        // Act
        builder.Build();

        // Assert
        identity.Id.Value.ShouldBe("cohesion.identity/identity/storefront");
        ((Guid)identity.Properties.IdentityId).ShouldBe(new Guid("10f6cd62-cdfb-547b-b508-af140a8c51aa"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should derive a different principal id in another tenant")]
    public void Build_InAnotherTenant_ShouldDeriveDifferentPrincipalId()
    {
        // Arrange
        var app = new TestAppResource("storefront");
        var identity = app.WithIdentity();
        var builder = CreateBuilder(_otherTenantId).AddResource(app);

        // Act
        builder.Build();

        // Assert
        ((Guid)identity.Properties.IdentityId).ShouldBe(new Guid("0b7a8a6a-f701-5891-bb32-00ef4dc6e6e0"));
        ((Guid)identity.Properties.IdentityId).ShouldNotBe(new Guid("10f6cd62-cdfb-547b-b508-af140a8c51aa"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - IdentityId: Should throw before the model is built")]
    public void IdentityId_BeforeBuild_ShouldThrow()
    {
        // Arrange
        var identity = new IdentityResource("storefront");

        // Act
        Action read = () => _ = identity.Properties.IdentityId;

        // Assert
        read.ShouldThrow<InvalidOperationException>();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - IdentityId: Should throw for an identity added as a plain resource")]
    public void IdentityId_AfterBuildAsPlainResource_ShouldThrow()
    {
        // Arrange
        var identity = new IdentityResource("orphan");
        var builder = CreateBuilder(_tenantId).AddResource(identity);
        builder.Build();

        // Act
        Action read = () => _ = identity.Properties.IdentityId;

        // Assert
        read.ShouldThrow<InvalidOperationException>().Message.ShouldContain("WithIdentity", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - WithIdentity: Should refuse a second identity on a resource")]
    public void WithIdentity_WhenResourceHasIdentity_ShouldRefuseSecondIdentity()
    {
        // Arrange
        var app = new TestAppResource("storefront");
        app.WithIdentity();

        // Act
        var attach = () => app.WithIdentity("storefront-operations");

        // Assert
        attach.ShouldThrow<InvalidOperationException>();
        app.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should record the prerequisites of a role assignment on its owner")]
    public void Build_WithRoleAssignmentOnOwner_ShouldRecordPrerequisites()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var app = new TestAppResource("storefront");
        var identity = app.WithIdentity();
        identity.AddRoleAssignment("storefront-reader", role.Id, app.Id);
        var builder = CreateBuilder(_tenantId).AddResource(app).AddResource(role);

        // Act
        var model = builder.Build();

        // Assert
        model.Definitions.Single(entry => entry.Resource == app).Resource.DependsOn.ShouldBe([identity.Id]);
        model.Definitions.Single(entry => entry.Resource == identity).Resource.DependsOn.ShouldBeEmpty();
        model.Definitions.Single(entry => entry.Resource == role).Resource.DependsOn.ShouldBeEmpty();
        var assignment = model.Definitions.Single(entry => entry.Resource is IdentityRoleAssignmentResource);
        assignment.Resource.DependsOn.ShouldBe([identity.Id, role.Id], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should record the properties of a role assignment's grant")]
    public void Build_WithRoleAssignment_ShouldRecordGrantProperties()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var scope = new TestAppResource("catalog");
        var builder = CreateBuilder(_tenantId)
            .AddResource(role)
            .AddResource(scope);
        builder.Identity.AddIdentity("worker", (_, identity) => identity.AddRoleAssignment("worker-reader", role.Id, scope.Id));

        // Act
        var model = builder.Build();

        // Assert
        var identity = model.GetResourceOfType<IdentityResource>().Single();
        var assignment = model.GetResourceOfType<IdentityRoleAssignmentResource>().Single();
        assignment.Properties.IdentityId.ShouldBe(identity.Properties.IdentityId);
        assignment.Properties.RoleId.ShouldBe(role.Id);
        assignment.Properties.ScopeId.ShouldBe(scope.Id);
        model.Definitions.Single(entry => entry.Resource == assignment).Resource.DependsOn.ShouldNotContain(scope.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should refuse a model that grants an undeclared role")]
    public void Build_WithUndeclaredRole_ShouldRefuseModel()
    {
        // Arrange
        var app = new TestAppResource("storefront");
        app.WithIdentity().AddRoleAssignment(
            "storefront-reader", ResourceId.GetIdentityRoleDefinitionId("reader"), "test.app/app/storefront");
        var builder = CreateBuilder(_tenantId).AddResource(app);

        // Act
        var build = () => builder.Build();

        // Assert
        build.ShouldThrow<Exception>();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should keep ids and edges when repeated")]
    public void Build_WhenRepeated_ShouldKeepIdsAndEdges()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var app = new TestAppResource("storefront");
        app.WithIdentity().AddRoleAssignment("storefront-reader", role.Id, "test.app/app/storefront");
        var builder = CreateBuilder(_tenantId).AddResource(app).AddResource(role);

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        Describe(second).ShouldBe(Describe(first));
        app.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - WithIdentity: Should reuse the attached identity for the same name")]
    public void WithIdentity_WithSameName_ShouldReuseAttachedIdentity()
    {
        // Arrange
        var app = new TestAppResource("storefront");
        var first = app.WithIdentity();

        // Act
        var second = app.WithIdentity("storefront");

        // Assert
        second.ShouldBeSameAs(first);
        app.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - AddRoleAssignment: Should keep the existing assignment for the same grant")]
    public void AddRoleAssignment_WithSameGrant_ShouldKeepExistingAssignment()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var identity = new IdentityResource("worker").AddRoleAssignment("worker-reader", role.Id, role.Id);

        // Act
        identity.AddRoleAssignment("worker-reader", role.Id, role.Id);

        // Assert
        identity.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - AddRoleAssignment: Should throw for the same name on a different scope")]
    public void AddRoleAssignment_WithSameNameAndDifferentScope_ShouldThrow()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var scope = new TestAppResource("catalog");
        var identity = new IdentityResource("worker").AddRoleAssignment("worker-reader", role.Id, role.Id);

        // Act
        Action add = () => identity.AddRoleAssignment("worker-reader", role.Id, scope.Id);

        // Assert
        add.ShouldThrow<InvalidOperationException>().Message.ShouldContain("worker-reader");
        identity.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should repeat the entries of a deferred identity on a supplied resource")]
    public void Build_WithDeferredIdentityOnSuppliedResource_ShouldRepeatEntries()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var app = new TestAppResource("storefront");
        var builder = CreateBuilder(_tenantId)
            .AddResource(role)
            .AddResource(_ =>
            {
                app.WithIdentity().AddRoleAssignment("storefront-reader", role.Id, app.Id);
                return app;
            });

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        second.Definitions.Select(entry => entry.Resource).ShouldBe(first.Definitions.Select(entry => entry.Resource));
        for (var index = 0; index < first.Definitions.Count; index++)
        {
            second.Definitions[index].Resource.DependsOn.ShouldBe(first.Definitions[index].Resource.DependsOn);
        }
        app.Bindings.Count.ShouldBe(1);
        var identity = second.GetResourceOfType<IdentityResource>().Single();
        identity.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should grant the configured role through a required role reference")]
    public void Build_WithRequiredRoleReference_ShouldGrantConfiguredRole()
    {
        // Arrange
        var builder = CreateBuilder(_tenantId);
        var reader = AddReaderRole(builder);
        IdentityRoleDefinitionResource? required = null;
        builder.AddResource(context =>
        {
            var definition = context.Require(reader);
            required = definition;
            var resource = new TestAppResource("storefront");
            resource.WithIdentity("storefront-operations").AddRoleAssignment(definition, resource.Id);
            return resource;
        });

        // Act
        var model = builder.Build();

        // Assert
        var role = model.GetResourceOfType<IdentityRoleDefinitionResource>().Single();
        var app = model.GetResourceOfType<TestAppResource>().Single();
        var identity = model.GetResourceOfType<IdentityResource>().Single();
        var assignment = model.GetResourceOfType<IdentityRoleAssignmentResource>().Single();
        required.ShouldBeSameAs(role);
        reader.Id.ShouldBe(role.Id);
        role.Properties.Permissions.Count.ShouldBe(1);
        model.Definitions.Single(entry => entry.Resource == role).Resource.DependsOn.ShouldBeEmpty();
        model.Definitions.Single(entry => entry.Resource == identity).Resource.DependsOn.ShouldBeEmpty();
        model.Definitions.Single(entry => entry.Resource == app).Resource.DependsOn.ShouldBe([role.Id, identity.Id], ignoreOrder: true);
        model.Definitions.Single(entry => entry.Resource == assignment).Resource.DependsOn.ShouldBe([identity.Id, role.Id], ignoreOrder: true);
        assignment.Name.Value.ShouldBe("storefront-operations-storefront-reader");
        assignment.Properties.IdentityId.ShouldBe(identity.Properties.IdentityId);
        assignment.Properties.RoleId.ShouldBe(role.Id);
        assignment.Properties.ScopeId.ShouldBe(app.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should repeat the model with a fresh role when a role reference is required twice")]
    public void Build_WithRequiredRoleReferenceTwice_ShouldRepeatModelWithFreshRole()
    {
        // Arrange
        var builder = CreateBuilder(_tenantId);
        var reader = AddReaderRole(builder);
        builder.AddResource(context =>
        {
            var definition = context.Require(reader);
            var resource = new TestAppResource("storefront");
            resource.WithIdentity("storefront-operations").AddRoleAssignment(definition, resource.Id);
            return resource;
        });

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        Describe(second).ShouldBe(Describe(first));
        var firstRole = first.GetResourceOfType<IdentityRoleDefinitionResource>().Single();
        var secondRole = second.GetResourceOfType<IdentityRoleDefinitionResource>().Single();
        secondRole.ShouldNotBeSameAs(firstRole);
        secondRole.Properties.Permissions.Count.ShouldBe(1);
        second.GetResourceOfType<IdentityRoleAssignmentResource>().Single().Name.Value
            .ShouldBe("storefront-operations-storefront-reader");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - Build: Should build the same model from a role reference as from a role")]
    public void Build_WithRoleReferenceInsteadOfRole_ShouldBuildSameModel()
    {
        // Arrange
        var byRole = CreateBuilder(_tenantId);
        var byRoleReader = AddReaderRole(byRole);
        byRole.AddResource(context =>
        {
            var definition = context.Require(byRoleReader);
            var resource = new TestAppResource("storefront");
            resource.WithIdentity("storefront-operations").AddRoleAssignment(definition, resource.Id);
            return resource;
        });
        var byReference = CreateBuilder(_tenantId);
        var byReferenceReader = AddReaderRole(byReference);
        byReference.AddResource(context =>
        {
            context.Require(byReferenceReader);
            var resource = new TestAppResource("storefront");
            resource.WithIdentity("storefront-operations").AddRoleAssignment(byReferenceReader, resource.Id);
            return resource;
        });

        // Act
        var expected = byRole.Build();
        var actual = byReference.Build();

        // Assert
        Describe(actual).ShouldBe(Describe(expected));
        var expectedAssignment = expected.GetResourceOfType<IdentityRoleAssignmentResource>().Single();
        var actualAssignment = actual.GetResourceOfType<IdentityRoleAssignmentResource>().Single();
        actualAssignment.Name.ShouldBe(expectedAssignment.Name);
        actualAssignment.Properties.RoleId.ShouldBe(expectedAssignment.Properties.RoleId);
        actualAssignment.Properties.ScopeId.ShouldBe(expectedAssignment.Properties.ScopeId);
        actualAssignment.Properties.IdentityId.ShouldBe(expectedAssignment.Properties.IdentityId);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - AddRoleAssignment: Should use the given name with a role reference")]
    public void AddRoleAssignment_WithRoleReferenceAndName_ShouldUseGivenName()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var builder = CreateBuilder(_tenantId)
            .AddResource(role)
            .AddResource(_ =>
            {
                var app = new TestAppResource("storefront");
                app.WithIdentity("worker").AddRoleAssignment(role, app.Id, "worker-can-read");
                return app;
            });

        // Act
        var model = builder.Build();

        // Assert
        model.GetResourceOfType<IdentityRoleAssignmentResource>().Single().Name.Value.ShouldBe("worker-can-read");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - AddRoleAssignment: Should throw a conflict for a derived name on a second scope")]
    public void AddRoleAssignment_WithDerivedNameOnSecondScope_ShouldThrowConflict()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var first = new TestAppResource("storefront");
        var second = new TestAppResource("catalog");
        var identity = new IdentityResource("worker").AddRoleAssignment(role, first.Id);

        // Act
        Action add = () => identity.AddRoleAssignment(role, second.Id);

        // Assert
        add.ShouldThrow<InvalidOperationException>().Message.ShouldContain("worker-reader");
        identity.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - AddRoleAssignment: Should add an assignment for an explicit name on a second scope")]
    public void AddRoleAssignment_WithExplicitNameOnSecondScope_ShouldAddAssignment()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var catalog = new TestAppResource("catalog");
        var builder = CreateBuilder(_tenantId)
            .AddResource(role)
            .AddResource(catalog)
            .AddResource(_ =>
            {
                var app = new TestAppResource("storefront");
                app.WithIdentity("worker")
                    .AddRoleAssignment(role, app.Id)
                    .AddRoleAssignment(role, catalog.Id, "worker-reader-catalog");
                return app;
            });

        // Act
        var model = builder.Build();

        // Assert
        model.GetResourceOfType<IdentityRoleAssignmentResource>().Select(assignment => assignment.Name.Value)
            .ShouldBe(["worker-reader", "worker-reader-catalog"], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Identity] - AddRoleAssignment: Should throw FormatException for a derived name that is too long")]
    public void AddRoleAssignment_WithTooLongDerivedName_ShouldThrowFormatException()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource(new string('r', 32));
        var identity = new IdentityResource(new string('i', 32));

        // Act
        Action add = () => identity.AddRoleAssignment(role, role.Id);

        // Assert
        var exception = add.ShouldThrow<FormatException>();
        exception.Message.ShouldContain($"{new string('i', 32)}-{new string('r', 32)}");
        exception.Message.ShouldContain("Pass an assignment name");
        identity.Bindings.Count.ShouldBe(0);
    }

    private static ResourceReference<IdentityRoleDefinitionResource> AddReaderRole(ResourceModelBuilder builder)
        => builder.Identity.AddRoleDefinition("storefront-reader", (_, role) =>
            role.Properties.Permissions.Add(new RoleDefinitionPermission { Value = "web.read" }));

    private static ResourceModelBuilder CreateBuilder(TenantId tenantId)
        => new(new ApplicationId(tenantId, "storefront"));

    private static string[] Describe(ResourceModel model)
        => [.. model.Definitions.Select(entry => $"{entry.Resource.Id}<-{string.Join(',', entry.Resource.DependsOn.Select(id => id.Value).Order())}")];
}

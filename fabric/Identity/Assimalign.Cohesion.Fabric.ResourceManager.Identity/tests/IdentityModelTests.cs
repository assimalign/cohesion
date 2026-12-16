using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests;

public sealed class IdentityModelTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - Change: Should derive the principal from the changed identity reference")]
    public void Change_WithNewIdentityReference_ShouldDeriveTheNewPrincipal()
    {
        var builder = new ResourceModelBuilder(_storefront);
        var role = builder.Identity.AddRoleDefinition("reader");
        ResourceId scope = "test.app/app/catalog";
        var current = builder.Identity.AddIdentity("worker",
            (_, identity) => identity.AddRoleAssignment("worker-reader", role.Id, scope));
        var replacement = builder.Identity.AddIdentity("replacement");
        var model = builder.Build();
        var definition = model.Definitions.Single(entry => entry.Resource is IdentityRoleAssignmentResource);
        var options = new ResourcePatchOptions().Add<IdentityRoleAssignmentResourceProperties>(ResourceCategory.IdentityRoleAssignment);
        var value = Encoding.UTF8.GetBytes($"\"{replacement.Id.Value}\"");

        model.Scope.IsApplication(out var application).ShouldBeTrue();
        var changed = ResourcePatchDocument.ApplySerialized(definition, options, application, [new("identityResourceId", value)])
            .Resource.ShouldBeOfType<IdentityRoleAssignmentResource>();
        changed.Properties!.IdentityResourceId.ShouldBe(replacement.Id);
        changed.Properties.IdentityId.ShouldBe(IdentityId.FromResource(new ResourceAddress(model.Scope, replacement.Id)));
        var original = definition.Resource.ShouldBeOfType<IdentityRoleAssignmentResource>();
        original.Properties!.IdentityResourceId.ShouldBe(current.Id);
        original.Properties.IdentityId.ShouldBe(IdentityId.FromResource(new ResourceAddress(model.Scope, current.Id)));
    }

    private static readonly ApplicationId _storefront = new(new TenantId("playground"), "storefront");
    private static readonly ApplicationId _catalog = new(new TenantId("playground"), "catalog");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - ValidateAsync: Should report each permission that is not namespace/type/operation")]
    public async Task ValidateAsync_WithInvalidPermissions_ShouldReportEach()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_storefront);
        builder.Identity.AddRoleDefinition("operator", (_, role) =>
        {
            foreach (var value in new[] { "cohesion.web/app/read", "cohesion.web/app/write", "cohesion.fabric/application/deploy",
                "cohesion.web/app/actions/restart", "web.read", "cohesion.web/app/delete", "cohesion.web/app/actions/", null })
            {
                role.Properties.Permissions.Add(new RoleDefinitionPermission { Value = value });
            }
        });
        var definition = builder.Build().Definitions.Single(entry => entry.Resource is IdentityRoleDefinitionResource);
        var context = new ResourceValidationContext();

        // Act
        await definition.Resource.ValidateAsync(context);

        // Assert
        context.HasError.ShouldBeTrue();
        context.Diagnostics.Select(static diagnostic => diagnostic.Code).Distinct().ShouldBe(["IdentityPermissionInvalid"]);
        context.Diagnostics.Select(static diagnostic => diagnostic.Path)
            .ShouldBe(["permissions[4].value", "permissions[5].value", "permissions[6].value", "permissions[7].value"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - Build: Should derive the role ID from the role's address")]
    public void Build_WithRoleDefinition_ShouldDeriveRoleIdFromAddress()
    {
        // Arrange & Act
        var first = BuildRole(_storefront);
        var again = BuildRole(_storefront);
        var other = BuildRole(_catalog);

        // Assert
        first.Properties.RoleId.ShouldNotBe(default);
        again.Properties.RoleId.ShouldBe(first.Properties.RoleId);
        other.Properties.RoleId.ShouldNotBe(first.Properties.RoleId);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - Build: Should record the identity resource on both role assignment paths")]
    public void Build_WithRoleAssignments_ShouldRecordIdentityResourceId()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_storefront);
        var reader = builder.Identity.AddRoleDefinition("reader");
        builder.Identity.AddIdentity("worker", (_, identity) => identity.AddRoleAssignment(reader, ResourceId.GetIdentityRoleDefinitionId("reader")));
        builder.Identity.AddIdentity("auditor");
        builder.Identity.AddRoleAssignment("auditor-reader", ResourceId.GetIdentityId("auditor"),
            ResourceId.GetIdentityRoleDefinitionId("reader"), ResourceId.GetIdentityRoleDefinitionId("reader"));

        // Act
        var model = builder.Build();

        // Assert
        var assignments = model.Definitions.Select(static entry => entry.Resource).OfType<IdentityRoleAssignmentResource>().ToList();
        assignments.Count.ShouldBe(2);
        assignments.Select(static assignment => assignment.Properties.IdentityResourceId)
            .ShouldBe([ResourceId.GetIdentityId("worker"), ResourceId.GetIdentityId("auditor")], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - Build: Should give a plain role the declared role ID when an identity's assignment grants it")]
    public void Build_WithPlainRoleGrantedByIdentity_ShouldMatchDeclaredRoleId()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var builder = new ResourceModelBuilder(_storefront)
            .AddResource(role)
            .AddResource(_ => new IdentityResource("worker").AddRoleAssignment("worker-reader", role.Id, role.Id));

        // Act
        builder.Build();

        // Assert
        role.Properties.RoleId.ShouldBe(BuildRole(_storefront).Properties.RoleId);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - Build: Should give a plain role the declared role ID when a builder assignment grants it")]
    public void Build_WithPlainRoleGrantedByBuilder_ShouldMatchDeclaredRoleId()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");
        var builder = new ResourceModelBuilder(_catalog).AddResource(role);
        builder.Identity.AddIdentity("worker");
        builder.Identity.AddRoleAssignment("worker-reader", ResourceId.GetIdentityId("worker"), role.Id, role.Id);

        // Act
        builder.Build();

        // Assert
        role.Properties.RoleId.ShouldBe(BuildRole(_catalog).Properties.RoleId);
        role.Properties.RoleId.ShouldNotBe(BuildRole(_storefront).Properties.RoleId);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - Build: Should leave a plain role that nothing grants without a role ID")]
    public void Build_WithPlainRoleNotGranted_ShouldKeepDefaultRoleId()
    {
        // Arrange
        var role = new IdentityRoleDefinitionResource("reader");

        // Act
        new ResourceModelBuilder(_storefront).AddResource(role).Build();

        // Assert
        role.Properties.RoleId.ShouldBe(default);
    }

    private static IdentityRoleDefinitionResource BuildRole(ApplicationId application)
    {
        var builder = new ResourceModelBuilder(application);
        builder.Identity.AddRoleDefinition("reader");
        return builder.Build().Definitions.Select(static entry => entry.Resource).OfType<IdentityRoleDefinitionResource>().Single();
    }
}

using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Identity.Tests;

public sealed class IdentityProviderTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - AddIdentityProvider: Should add one provider per identity category")]
    public void AddIdentityProvider_ShouldAddThreeCategories()
    {
        // Arrange
        var builder = new CapturingBuilder();

        // Act
        builder.AddIdentityProvider(new RecordingIdentityProvider());

        // Assert
        builder.Providers.Select(static provider => provider.Category)
            .ShouldBe([ResourceCategory.Identity, ResourceCategory.IdentityRoleDefinition, ResourceCategory.IdentityRoleAssignment]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - AddIdentityProvider: Should register patch contracts for all three identity categories")]
    public void AddIdentityProvider_ShouldRegisterPatchContracts()
    {
        // Arrange
        var builder = new CapturingBuilder();

        // Act
        builder.AddIdentityProvider(new RecordingIdentityProvider());

        // Assert
        builder.PatchOptions.TryGetContract(ResourceCategory.Identity, out _).ShouldBeTrue();
        builder.PatchOptions.TryGetContract(ResourceCategory.IdentityRoleDefinition, out _).ShouldBeTrue();
        builder.PatchOptions.TryGetContract(ResourceCategory.IdentityRoleAssignment, out _).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - AddIdentityProvider: Should set the identity provider as the access provider")]
    public async Task AddIdentityProvider_ShouldSetAccessProvider()
    {
        // Arrange
        var identity = new RecordingIdentityProvider();
        var builder = new CapturingBuilder();
        var address = new ResourceAddress(_application, new IdentityResource("operations").Id);

        // Act
        builder.AddIdentityProvider(identity);
        var onApplication = await builder.AccessProvider!.CheckAccessAsync("token", "cohesion.fabric/application/deploy", _application);
        var onResource = await builder.AccessProvider.CheckAccessAsync("token", "cohesion.identity/identity/read", address);

        // Assert
        builder.AccessProvider.ShouldBeSameAs(identity);
        onApplication.ShouldBeFalse();
        onResource.ShouldBeFalse();
        identity.Calls.ShouldBe([
            $"check token cohesion.fabric/application/deploy {_application}",
            $"check token cohesion.identity/identity/read {address}"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - ReconcileAsync: Should reach ApplyAsync for an identity")]
    public async Task ReconcileAsync_WithIdentity_ShouldReachIdentityApply()
    {
        // Arrange
        var (identity, provider) = Arrange();
        var resource = new IdentityResource("operations");

        // Act
        var result = await Find(provider, ResourceCategory.Identity).ReconcileAsync(Context(resource));

        // Assert
        result.State.ShouldBe(ProviderResourceReconcileState.Ready);
        identity.Calls.ShouldBe(["identity operations"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - ReconcileAsync: Should reach ApplyAsync for a role definition")]
    public async Task ReconcileAsync_WithRoleDefinition_ShouldReachRoleApply()
    {
        // Arrange
        var (identity, provider) = Arrange();
        var resource = new IdentityRoleDefinitionResource("reader");

        // Act
        var plan = await Find(provider, ResourceCategory.IdentityRoleDefinition).PlanAsync(resource);
        await Find(provider, ResourceCategory.IdentityRoleDefinition).ReconcileAsync(Context(resource));

        // Assert
        plan.Children.ShouldBeEmpty();
        identity.Calls.ShouldBe(["role reader"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - ReconcileAsync: Should reach ApplyAsync for a role assignment")]
    public async Task ReconcileAsync_WithRoleAssignment_ShouldReachAssignmentApply()
    {
        // Arrange
        var (identity, provider) = Arrange();
        var resource = new IdentityRoleAssignmentResource("operations-reader");

        // Act
        await Find(provider, ResourceCategory.IdentityRoleAssignment).ReconcileAsync(Context(resource));

        // Assert
        identity.Calls.ShouldBe(["assignment operations-reader"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - ReleaseAsync: Should reach RemoveAsync")]
    public async Task ReleaseAsync_ShouldReachRemove()
    {
        // Arrange
        var (identity, provider) = Arrange();
        var resource = new IdentityRoleAssignmentResource("operations-reader");

        // Act
        var released = await Find(provider, ResourceCategory.IdentityRoleAssignment).ReleaseAsync(Context(resource));

        // Assert
        released.ShouldBeTrue();
        identity.Calls.ShouldBe(["remove operations-reader"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Identity] - ReleaseAsync: Should confirm all absent identity categories on retry")]
    public async Task ReleaseAsync_WithAbsentIdentityResources_ShouldSucceedOnEveryRetry()
    {
        var (identity, builder) = Arrange();
        Resource[] resources =
        [
            new IdentityResource("operations"),
            new IdentityRoleDefinitionResource("reader"),
            new IdentityRoleAssignmentResource("operations-reader")
        ];

        foreach (var resource in resources)
        {
            var provider = Find(builder, resource.Id.Category);
            var context = Context(resource);
            (await provider.ReleaseAsync(context)).ShouldBeTrue();
            (await provider.ReleaseAsync(context)).ShouldBeTrue();
        }
        identity.Calls.ShouldBe(["remove operations", "remove operations", "remove reader", "remove reader",
            "remove operations-reader", "remove operations-reader"]);
    }

    private static (RecordingIdentityProvider Identity, CapturingBuilder Builder) Arrange()
    {
        var identity = new RecordingIdentityProvider();
        var builder = new CapturingBuilder();
        builder.AddIdentityProvider(identity);
        return (identity, builder);
    }

    private static IResourceManagerProvider Find(CapturingBuilder builder, ResourceCategory category)
        => builder.Providers.Single(provider => provider.Category == category);

    private static ProviderResourceOperationContext Context(Resource resource) => new()
    {
        Address = new ResourceAddress(_application, resource.Id),
        Resource = resource,
        Plan = new ProviderResourcePlan(),
        Outputs = new System.Collections.Generic.Dictionary<ResourceOutputReference, string>(),
    };
}

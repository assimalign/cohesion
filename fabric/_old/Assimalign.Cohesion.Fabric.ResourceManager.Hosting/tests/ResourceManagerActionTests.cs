using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerActionTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - InvokeActionAsync: Should dispatch a declared verb and check the revision and input type")]
    public async Task InvokeActionAsync_WithDeclaredVerb_ShouldDispatchToProvider()
    {
        // Arrange
        var provider = new ActionProvider();
        var manager = ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(provider)).Build();
        var resource = new TestResource("owner");
        var deployed = await manager.DeployAsync(new ResourceModelBuilder(_application).AddResource(resource).Build());
        ResourceActionRequest Request(long revision, string action, object input)
            => new(_application.Tenant, _application, resource.Id, revision, action, input);

        // Act
        var result = await manager.InvokeActionAsync(Request(deployed.Revision, ActionProvider.Verb, "now"));

        // Assert
        result.Value.ShouldBeOfType<ResourceActionResult>().Output.ShouldBe("restart now");
        provider.Invoked.ShouldHaveSingleItem().Request.Resource.ShouldBe(resource.Id);
        await Should.ThrowAsync<InvalidOperationException>(() => manager.InvokeActionAsync(Request(deployed.Revision + 1, ActionProvider.Verb, "now")).AsTask());
        await Should.ThrowAsync<ArgumentException>(() => manager.InvokeActionAsync(Request(deployed.Revision, ActionProvider.Verb, 42)).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => manager.InvokeActionAsync(Request(deployed.Revision, "stop", "now")).AsTask());
        var mismatched = Request(deployed.Revision, ActionProvider.Verb, "now") with { TenantId = new TenantId("other") };
        await Should.ThrowAsync<KeyNotFoundException>(() => manager.InvokeActionAsync(mismatched).AsTask());
        provider.Invoked.Count.ShouldBe(1);
    }
}

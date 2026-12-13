using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Provider.Tests;

public sealed class ResourceModelProviderTests
{
    [Fact]
    public async Task BuildModelAsync_CreatesAFreshTenantModelForEachCall()
    {
        var provider = new ResourceModelProvider(
            () => new ResourceModelBuilder(new TenantId("bookstore")).Build());

        var first = await provider.BuildModelAsync();
        var second = await provider.BuildModelAsync();

        first.Scope.GetPath().ShouldBe("tenants/bookstore");
        second.ShouldNotBeSameAs(first);
        provider.Programs.ShouldBeEmpty();
    }

    [Fact]
    public async Task BuildModelAsync_RejectsInvalidResourcesBeforeTheyReachTheHost()
    {
        var provider = new ResourceModelProvider(() => new ResourceModelBuilder(new TenantId("bookstore"))
            .AddResource(new InvalidResource()).Build());

        var error = await Should.ThrowAsync<InvalidOperationException>(() => provider.BuildModelAsync());

        error.Message.ShouldContain("test/service/users");
        error.Message.ShouldContain("MissingPort");
        error.Message.ShouldContain("properties.port");
    }

    [Fact]
    public async Task BuildModelAsync_CancellationPreventsTheDeclarationFromRunning()
    {
        var provider = new ResourceModelProvider(() => throw new InvalidOperationException());

        await Should.ThrowAsync<OperationCanceledException>(() => provider.BuildModelAsync(new CancellationToken(true)));
    }

    private sealed class InvalidResource() : Resource("users", new ResourceCategory("test", "service"))
    {
        public override ValueTask ValidateAsync(ResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            context.AddDiagnostic(new(ResourceDiagnosticSeverity.Error, "MissingPort", "Specify a port.", "properties.port"));
            return ValueTask.CompletedTask;
        }
    }
}

using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.RpcContracts.LanguageServerProvider;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

#pragma warning disable VSEXTPREVIEW_LSP // Exercise the same preview provider API as the extension.
/// <summary>Checks provider activation without starting Visual Studio or a host process.</summary>
public sealed class QueryLanguageServerProviderTests
{
    /// <summary>Missing endpoints and failed initialization both suspend activation until a new endpoint arrives.</summary>
    /// <returns>The provider state check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Language: Should re-enable a failed provider on host replacement")]
    public async Task CreateServerConnection_FailedStart_ShouldWaitForHostAvailabilityAsync()
    {
        // Arrange
        var services = new ProviderServices();
        using var extension = new CohesionExtension();
        var extensibility = new VisualStudioExtensibility(services, services, services);
        using var session = new ShellSession(extensibility, CancellationToken.None);
        session.Tree.CanRestart = true;
        using var provider = new QueryLanguageServerProvider(session, extension, extensibility);

        // Act and assert
        (await provider.CreateServerConnectionAsync(CancellationToken.None)).ShouldBeNull();
        provider.Enabled.ShouldBeFalse();
        session.SetLanguageEndpoint(@"\\.\pipe\first");
        provider.Enabled.ShouldBeTrue();
        await provider.OnServerInitializationResultAsync(ServerInitializationResult.Failed, null, CancellationToken.None);
        provider.Enabled.ShouldBeFalse();
        session.SetLanguageEndpoint(null);
        session.SetLanguageEndpoint(@"\\.\pipe\replacement");
        provider.Enabled.ShouldBeTrue();
    }
}
#pragma warning restore VSEXTPREVIEW_LSP

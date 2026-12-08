using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Tests;

public sealed class FrameworkExtensionsHideTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk] - Framework extensions: Should hide the shared framework's Microsoft.Extensions types from the compiler")]
    public async Task Build_WithFrameworkExtensionsType_ReportsCS0234()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create("FrameworkExtensionsConsumer");

        // Act
        DotNetBuildResult result = await workspace.BuildAsync(
            "FrameworkExtensionsConsumer",
            timeout.Token);

        // Assert
        result.ExitCode.ShouldNotBe(0, result.Output);
        result.Output.ShouldContain("CS0234");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk] - Framework extensions: Should keep them when CohesionHideFrameworkExtensions is false")]
    public async Task Build_WithHideTurnedOff_Succeeds()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create("FrameworkExtensionsConsumer");

        // Act
        DotNetBuildResult result = await workspace.BuildAsync(
            "FrameworkExtensionsConsumer",
            ["CohesionHideFrameworkExtensions=false"],
            timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
    }
}

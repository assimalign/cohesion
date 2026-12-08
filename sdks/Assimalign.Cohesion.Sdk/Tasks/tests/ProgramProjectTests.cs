using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Tests;

/// <summary>
/// Verifies what the packed base SDK answers a build that asks which fabric resource a project backs.
/// </summary>
public sealed class ProgramProjectTests
{
    private const string fixture = "SdkPinValidationConsumer";
    private const string target = "GetCohesionProgramProject";

    [Fact(DisplayName = "Cohesion Test [Sdk] - GetCohesionProgramProject: Should return the project with its name, assembly name and resource type")]
    public async Task GetCohesionProgramProject_WithAResourceType_ShouldReturnTheProject()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(fixture);

        // Act
        DotNetBuildResult result = await workspace.GetTargetResultAsync(
            fixture,
            target,
            ["CohesionProgramResourceType=Contoso.Fabric.QueueResource", "AssemblyName=Contoso.Queue"],
            timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
        JsonElement items = ReadItems(document);
        items.GetArrayLength().ShouldBe(1);
        JsonElement item = items[0];
        Path.GetFullPath(item.GetProperty("FullPath").GetString()!).ShouldBe(Path.GetFullPath(workspace.ProjectFile(fixture)));
        item.GetProperty("CohesionProgramName").GetString().ShouldBe(fixture);
        item.GetProperty("CohesionProgramAssemblyName").GetString().ShouldBe("Contoso.Queue");
        item.GetProperty("CohesionProgramResourceType").GetString().ShouldBe("Contoso.Fabric.QueueResource");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk] - GetCohesionProgramProject: Should return nothing for a project that backs no resource")]
    public async Task GetCohesionProgramProject_WithoutAResourceType_ShouldReturnNothing()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(fixture);

        // Act
        DotNetBuildResult result = await workspace.GetTargetResultAsync(fixture, target, cancellationToken: timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
        ReadItems(document).GetArrayLength().ShouldBe(0);
    }

    private static JsonElement ReadItems(JsonDocument document)
        => document.RootElement.GetProperty("TargetResults").GetProperty(target).GetProperty("Items");
}

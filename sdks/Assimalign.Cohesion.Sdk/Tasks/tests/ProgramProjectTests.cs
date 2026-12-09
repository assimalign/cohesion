using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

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

    [Theory(DisplayName = "Cohesion Test [Sdk] - Program bridge: Should default on for resource programs and preserve opt-out")]
    [InlineData(true, false, null, "true")]
    [InlineData(false, true, null, "true")]
    [InlineData(true, false, "false", "false")]
    [InlineData(false, true, "false", "false")]
    [InlineData(false, false, null, "")]
    public async Task Evaluate_ProgramBridge_ShouldExposeTheExpectedValue(
        bool typeInProps, bool typeInProject, string? bridgeOverride, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(fixture);
        const string readBridge = "ReadProgramBridge";
        const string resourceType = "Contoso.Fabric.QueueResource";
        string projectPath = workspace.ProjectFile(fixture);
        XDocument project = XDocument.Load(projectPath);
        if (typeInProps)
        {
            var props = new XElement("Project", new XElement("PropertyGroup",
                new XElement("CohesionProgramResourceType", resourceType)));
            props.Save(Path.Combine(workspace.ProjectDirectory(fixture), "Area.props"));
            project.Root!.AddFirst(new XElement("Import", new XAttribute("Project", "Area.props")));
        }
        project.Root!.Add(
            new XElement("PropertyGroup",
                typeInProject ? new XElement("CohesionProgramResourceType", resourceType) : null,
                bridgeOverride is null ? null : new XElement("CohesionGenerateProgramBridge", bridgeOverride)),
            XElement.Parse("""
                <Target Name="ReadProgramBridge" Returns="@(_ProgramBridgeOption)">
                    <ItemGroup>
                        <_ProgramBridgeOption Include="Option" Bridge="$(CohesionGenerateProgramBridge)" />
                        <_ProgramBridgeOption Include="@(CompilerVisibleProperty)" />
                    </ItemGroup>
                </Target>
                """));
        project.Save(projectPath);

        DotNetBuildResult result = await workspace.GetTargetResultAsync(fixture, readBridge, cancellationToken: timeout.Token);

        result.ExitCode.ShouldBe(0, result.Output);
        using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
        JsonElement items = ReadItems(document, readBridge);
        items[0].GetProperty("Bridge").GetString().ShouldBe(expected);
        items.EnumerateArray().Count(item => item.GetProperty("Identity").GetString() == "CohesionGenerateProgramBridge")
            .ShouldBe(expected.Length == 0 ? 0 : 1);
    }

    private static JsonElement ReadItems(JsonDocument document, string targetName = target)
        => document.RootElement.GetProperty("TargetResults").GetProperty(targetName).GetProperty("Items");
}

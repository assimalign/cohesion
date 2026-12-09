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
    private const string imageTarget = "CohesionPublishProgramImage";

    [Fact(DisplayName = "Cohesion Test [Sdk] - CohesionPublishProgramImage: Should archive an image with a content-derived reference")]
    public async Task CohesionPublishProgramImage_WithAResourceType_ShouldArchiveThePublishedOutput()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(fixture);
        string directory = workspace.ProjectDirectory(fixture);
        string source = Path.Combine(directory, "Program.cs");
        string archive = Path.Combine(directory, "program.tar.gz");
        const string contentName = "published.txt";
        string content = Path.Combine(directory, contentName);
        string projectPath = workspace.ProjectFile(fixture);
        var project = XDocument.Load(projectPath);
        project.Root!.Add(new XElement("ItemGroup", new XElement("Content",
            new XAttribute("Include", contentName),
            new XAttribute("Condition", $"Exists('{contentName}')"),
            new XAttribute("CopyToPublishDirectory", "Always"))));
        project.Save(projectPath);
        string[] properties =
        [
            "OutputType=Exe",
            "CohesionProgramResourceType=Contoso.Fabric.QueueResource",
            $"CohesionProgramImageArchive={archive}",
        ];

        File.WriteAllText(source, """System.Console.WriteLine("first release");""");
        string first = await PublishAsync();
        File.Exists(archive).ShouldBeTrue();
        first.ShouldMatch("^sdkpinvalidationconsumer:[a-f0-9]{64}$");
        (await PublishAsync()).ShouldBe(first);

        File.WriteAllText(content, "published content");
        (await PublishAsync()).ShouldNotBe(first);
        File.Delete(content);
        (await PublishAsync()).ShouldBe(first);

        File.WriteAllText(source, """System.Console.WriteLine("second release");""");
        (await PublishAsync()).ShouldNotBe(first);

        async Task<string> PublishAsync()
        {
            var result = await workspace.GetTargetResultAsync(fixture, imageTarget, properties, timeout.Token);
            result.ExitCode.ShouldBe(0, result.Output);
            using var document = JsonDocument.Parse(result.StandardOutput);
            return ReadItems(document, imageTarget).EnumerateArray().ShouldHaveSingleItem().GetProperty("Identity").GetString()!;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sdk] - CohesionPublishProgramImage: Should do nothing for a project that backs no resource")]
    public async Task CohesionPublishProgramImage_WithoutAResourceType_ShouldReturnNothing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(fixture);
        string archive = Path.Combine(workspace.ProjectDirectory(fixture), "absent.tar.gz");
        var result = await workspace.GetTargetResultAsync(fixture, imageTarget,
            [$"CohesionProgramImageArchive={archive}"], timeout.Token);

        result.ExitCode.ShouldBe(0, result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput);
        ReadItems(document, imageTarget).GetArrayLength().ShouldBe(0);
        File.Exists(archive).ShouldBeFalse();
    }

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

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Tests;

/// <summary>
/// Verifies that the packed base SDK resolves a project name written in a ProjectReference.
/// </summary>
public sealed class NameOnlyProjectReferenceTests
{
    private const string consumer = "NameOnlyReferenceConsumer";
    private const string library = "NameOnlyReferenceLibrary";
    private const string pathLibrary = "SdkPinValidationConsumer";
    private const string readReferences = "ReadProjectReferences";

    [Theory(DisplayName = "Cohesion Test [Sdk] - Name-only ProjectReference: Should restore and build against the named project")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_WithNameOnlyReference_ShouldCompileAgainstTheProject(bool staticGraphRestore)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(consumer, library, pathLibrary);

        // Act
        DotNetBuildResult result = await workspace.BuildAsync(
            consumer,
            [$"RestoreUseStaticGraphEvaluation={staticGraphRestore}"],
            timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        result.Output.ShouldNotContain("MSB9008");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk] - Name-only ProjectReference: Should replace the name with the path and leave a path as declared")]
    public async Task Evaluate_WithNameAndPathReferences_ShouldReplaceOnlyTheName()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(consumer, library, pathLibrary);

        // Act
        JsonElement[] references = await ReadReferencesAsync(workspace, [], timeout.Token);

        // Assert
        references.Length.ShouldBe(2);
        JsonElement named = references.Single(reference => Text(reference, "Filename") == library);
        Path.GetFullPath(Text(named, "Identity")).ShouldBe(Path.GetFullPath(workspace.ProjectFile(library)));
        Text(named, "PrivateAssets").ShouldBe("all");
        JsonElement declared = references.Single(reference => Text(reference, "Filename") == pathLibrary);
        Text(declared, "Identity").Replace('\\', '/').ShouldBe($"../{pathLibrary}/{pathLibrary}.csproj");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk] - Name-only ProjectReference: Should leave every reference as declared without CohesionProjectReferences")]
    public async Task Evaluate_WithoutListedProjects_ShouldLeaveReferencesAsDeclared()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using ConsumerWorkspace workspace = ConsumerWorkspace.Create(consumer, library, pathLibrary);

        // Act
        JsonElement[] references = await ReadReferencesAsync(workspace, ["ListProjects=false"], timeout.Token);

        // Assert
        references.Select(reference => Text(reference, "Identity").Replace('\\', '/'))
            .ShouldBe([library, $"../{pathLibrary}/{pathLibrary}.csproj"]);
    }

    private static async Task<JsonElement[]> ReadReferencesAsync(
        ConsumerWorkspace workspace,
        string[] properties,
        CancellationToken cancellationToken)
    {
        DotNetBuildResult result = await workspace.GetTargetResultAsync(
            consumer, readReferences, properties, cancellationToken);
        result.ExitCode.ShouldBe(0, result.Output);
        using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
        return document.RootElement
            .GetProperty("TargetResults")
            .GetProperty(readReferences)
            .GetProperty("Items")
            .EnumerateArray()
            .Select(item => item.Clone())
            .ToArray();
    }

    private static string Text(JsonElement item, string metadata) => item.GetProperty(metadata).GetString()!;
}

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Xml.Schema;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Tests;

/// <summary>
/// Exercises value type generation through the packed base SDK.
/// </summary>
public sealed class ValueTypeSdkIntegrationTests
{
    private const string lifecycle = "ValueTypeLifecycle";

    /// <summary>
    /// Compiles every supported runtime type and runs the consumer's validation and JSON checks.
    /// </summary>
    /// <returns>A task that completes after the consumer exits.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - ValueType compiles all runtime types and round trips JSON without warnings")]
    public async Task Run_AllRuntimeTypes_UsesGeneratedMembersAndJsonContext()
    {
        // Arrange
        const string fixture = "ValueTypeConsumer";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(fixture);

        // Act
        DotNetBuildResult result = await workspace.RunAsync(fixture, timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        result.Output.ShouldNotContain("warning ");
        result.StandardOutput.ShouldContain("\"Blue\"", Case.Sensitive);
        string directory = GeneratedDirectory(workspace, fixture);
        Directory.GetFiles(directory, "*.generated.cs").Length.ShouldBe(10);
        File.ReadAllText(Path.Combine(directory, "ProductId.generated.cs"))
            .ShouldContain("// Generator: CreateValueTypesTask; ValueType: ", Case.Sensitive);
    }

    /// <summary>
    /// Checks that the SDK reports all invalid items and lists the same runtime types and kinds as the editor.
    /// </summary>
    /// <returns>A task that completes after checking the diagnostics.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - ValueType rejects Ulid, invalid Kind, rooted paths and paths outside the project")]
    public async Task Build_InvalidValueTypes_ReportsSdkItemAndMetadataNames()
    {
        // Arrange
        const string fixture = "InvalidValueTypes";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(fixture);
        XNamespace xs = XmlSchema.Namespace;
        var schema = XElement.Load(Path.Combine(ConsumerWorkspace.RepositoryRoot, "extensions", "VisualStudio",
            "Assimalign.Cohesion.VisualStudio", "src", "Schemas", "Assimalign.Cohesion.MSBuild.xsd"));

        string AllowedValues(string typeName) => string.Join(", ", schema.Elements(xs + "simpleType")
            .Single(type => (string?)type.Attribute("name") == typeName)
            .Descendants(xs + "enumeration")
            .Select(choice => choice.Attribute("value")!.Value));

        // Act
        DotNetBuildResult result = await workspace.BuildAsync(fixture, timeout.Token);

        // Assert
        result.ExitCode.ShouldNotBe(0, result.Output);
        result.Output.ShouldContain("COHVT001: ValueType 'OrderId.cs' has invalid or missing RuntimeType 'Ulid'. " +
            $"Allowed values: {AllowedValues("CohesionRuntimeType")}.", Case.Sensitive);
        result.Output.ShouldContain("COHVT003: ValueType 'OrderName.cs' has invalid or missing Kind 'Record'. " +
            $"Allowed values: {AllowedValues("CohesionValueTypeKind")}.", Case.Sensitive);
        string outside = Path.Combine("..", "Outside.cs");
        string rooted = Path.Combine(workspace.ProjectDirectory(fixture), "Rooted.cs");
        result.Output.ShouldContain($"COHVT007: ValueType '{outside}' has an invalid Include.", Case.Sensitive);
        result.Output.ShouldContain($"COHVT007: ValueType '{rooted}' has an invalid Include.", Case.Sensitive);
        result.Output.ShouldNotContain("CohesionValueType");
        Directory.GetFiles(workspace.RootDirectory, "*.generated.cs", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    /// <summary>
    /// Checks the project links, compiler inputs and incremental cleanup through removal of the last item.
    /// </summary>
    /// <returns>A task that completes after checking the successive builds.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - ValueType links each source once, preserves timestamps and removes stale files")]
    public async Task Build_ChangedItemList_LinksCurrentSourcesAndRemovesStaleFiles()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(lifecycle);
        string obj = Path.Combine(workspace.ProjectDirectory(lifecycle), "obj", "Debug", "net11.0");
        string directory = GeneratedDirectory(workspace, lifecycle);
        string order = Path.Combine(directory, "OrderId.generated.cs");
        string region = Path.Combine(directory, "Region.generated.cs");
        string[] links =
        [
            $"{order}|{Path.Combine("ValueObjects", "OrderId.generated.cs")}",
            $"{region}|{Path.Combine("ValueObjects", "Region.generated.cs")}"
        ];

        // Act
        DotNetBuildResult first = await workspace.BuildAsync(lifecycle, timeout.Token);

        // Assert
        first.ExitCode.ShouldBe(0, first.Output);
        File.ReadAllLines(Path.Combine(obj, "evaluated.txt")).ShouldBe(links, ignoreOrder: true);
        string[] compileItems = File.ReadAllLines(Path.Combine(obj, "compiled.txt"));
        compileItems.Count(path => path == order).ShouldBe(1);
        compileItems.Count(path => path == region).ShouldBe(1);
        string[] writes = File.ReadAllLines(Path.Combine(obj, "writes.txt"));
        writes.ShouldContain(order);
        writes.ShouldContain(region);

        // Backdate both files so a rewrite is observable even on coarse file systems.
        DateTime earlier = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(order, earlier);
        File.SetLastWriteTimeUtc(region, earlier);
        DateTime orderTime = File.GetLastWriteTimeUtc(order);
        DateTime regionTime = File.GetLastWriteTimeUtc(region);
        DotNetBuildResult unchanged = await workspace.BuildAsync(lifecycle, timeout.Token);
        unchanged.ExitCode.ShouldBe(0, unchanged.Output);
        File.ReadAllLines(Path.Combine(obj, "evaluated.txt")).ShouldBe(links, ignoreOrder: true);
        File.GetLastWriteTimeUtc(order).ShouldBe(orderTime);
        File.GetLastWriteTimeUtc(region).ShouldBe(regionTime);

        DotNetBuildResult removed = await workspace.BuildAsync(lifecycle, ["SkipRegion=true"], timeout.Token);
        removed.ExitCode.ShouldBe(0, removed.Output);
        File.Exists(region).ShouldBeFalse();
        File.GetLastWriteTimeUtc(order).ShouldBe(orderTime);
        File.ReadAllText(Path.Combine(obj, "compiled.txt")).ShouldNotContain("Region.generated.cs");

        // With no items the generator never runs, so incremental clean must remove the last file.
        DotNetBuildResult empty = await workspace.BuildAsync(lifecycle, ["SkipValueTypes=true"], timeout.Token);
        empty.ExitCode.ShouldBe(0, empty.Output);
        File.Exists(order).ShouldBeFalse();
        File.ReadAllText(Path.Combine(obj, "compiled.txt")).ShouldNotContain(".generated.cs");
    }

    /// <summary>
    /// Checks that only the inner builds link sources and that only Visual Studio restores them after Clean.
    /// </summary>
    /// <returns>A task that completes after checking all generated paths.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - Clean removes all value types and only Visual Studio restores each framework's sources")]
    public async Task Clean_MultipleTargetFrameworks_RegeneratesOnlyInVisualStudio()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(lifecycle);
        string project = workspace.ProjectDirectory(lifecycle);

        // Run the inner builds serially so a reusable worker cannot hold the redirected output open.
        string[] properties = ["MultiTarget=true", "SkipRegion=true", "BuildInParallel=false"];
        string[] expected =
        [
            Path.Combine(GeneratedDirectory(workspace, lifecycle, "net11.0"), "OrderId.generated.cs"),
            Path.Combine(GeneratedDirectory(workspace, lifecycle, "net10.0"), "OrderId.generated.cs")
        ];
        string[] Sources() => Directory.GetFiles(project, "*.generated.cs", SearchOption.AllDirectories);

        // Act
        DotNetBuildResult build = await workspace.BuildAsync(lifecycle, properties, timeout.Token);

        // Assert
        build.ExitCode.ShouldBe(0, build.Output);
        File.ReadAllText(Path.Combine(project, "obj", "Debug", "evaluated.txt")).ShouldNotContain(".generated.cs");
        Sources().ShouldBe(expected, ignoreOrder: true);

        DotNetBuildResult clean = await workspace.GetTargetResultAsync(lifecycle, "Clean", properties, timeout.Token);
        clean.ExitCode.ShouldBe(0, clean.Output);
        Sources().ShouldBeEmpty();

        string directory = GeneratedDirectory(workspace, lifecycle);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "Region.generated.cs"), "// orphan");
        DotNetBuildResult visualStudio = await workspace.GetTargetResultAsync(lifecycle, "Clean",
            [.. properties, "BuildingInsideVisualStudio=true"], timeout.Token);
        visualStudio.ExitCode.ShouldBe(0, visualStudio.Output);
        Sources().ShouldBe(expected, ignoreOrder: true);
    }

    /// <summary>
    /// Checks the editor's compiler arguments and cleans sources that only a design-time build wrote.
    /// </summary>
    /// <returns>A task that completes after a fresh build restores the sources.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - Clean deletes design-time value types without touching adjacent files")]
    public async Task CoreCompile_DesignTimeBuild_CleansOnlyGeneratedValueTypes()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(lifecycle);
        string project = workspace.ProjectDirectory(lifecycle);
        string directory = GeneratedDirectory(workspace, lifecycle);
        string order = Path.Combine(directory, "OrderId.generated.cs");
        string region = Path.Combine(directory, "Region.generated.cs");
        string sibling = Path.Combine(project, "obj", "Debug", "net11.0", "Cohesion", "Other.generated.cs");
        string nonGenerated = Path.Combine(directory, "Other.cs");

        // Act
        DotNetBuildResult result = await workspace.GetTargetResultAsync(lifecycle, "CoreCompile",
            ["DesignTimeBuild=true", "SkipCompilerExecution=true", "ProvideCommandLineArgs=true"], timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        File.Exists(order).ShouldBeTrue(result.Output);
        File.Exists(region).ShouldBeTrue(result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput);
        document.RootElement.GetProperty("TargetResults").GetProperty("CoreCompile").GetProperty("Items")
            .EnumerateArray().Select(item => item.GetProperty("Identity").GetString()!.Trim('"'))
            .Where(path => path.EndsWith(".generated.cs", StringComparison.Ordinal))
            .Select(path => Path.GetFullPath(path, project))
            .ShouldBe([order, region], ignoreOrder: true);

        File.WriteAllText(sibling, "// unrelated");
        File.WriteAllText(nonGenerated, "// keep");
        DotNetBuildResult clean = await workspace.GetTargetResultAsync(lifecycle, "Clean",
            ["SkipValueTypes=true"], timeout.Token);
        clean.ExitCode.ShouldBe(0, clean.Output);
        File.Exists(order).ShouldBeFalse();
        File.Exists(region).ShouldBeFalse();
        File.ReadAllText(sibling).ShouldBe("// unrelated");
        File.ReadAllText(nonGenerated).ShouldBe("// keep");

        DotNetBuildResult build = await workspace.BuildAsync(lifecycle, timeout.Token);
        build.ExitCode.ShouldBe(0, build.Output);
        File.Exists(order).ShouldBeTrue();
        File.Exists(region).ShouldBeTrue();
    }

    private static string GeneratedDirectory(ConsumerWorkspace workspace, string fixture, string framework = "net11.0") =>
        Path.Combine(workspace.ProjectDirectory(fixture), "obj", "Debug", framework, "Cohesion", "ValueTypes", "ValueObjects");
}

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
    [Fact(DisplayName = "Cohesion Test [Sdk] - ValueType rejects Ulid, invalid Kind and paths outside the project")]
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
        result.Output.ShouldContain("COHVT007: ValueType", Case.Sensitive);
        result.Output.ShouldNotContain("CohesionValueType");
        Directory.GetFiles(workspace.RootDirectory, "*.generated.cs", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    /// <summary>
    /// Checks that unchanged files keep their timestamps and that only the removed item disappears.
    /// </summary>
    /// <returns>A task that completes after checking the build and clean outputs.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - ValueType preserves timestamps, removes orphans and regenerates after Clean")]
    public async Task Build_ChangedItemList_PreservesUnchangedSourcesAndRestoresThemAfterClean()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(lifecycle);
        string obj = Path.Combine(workspace.ProjectDirectory(lifecycle), "obj");
        string directory = GeneratedDirectory(workspace, lifecycle);
        string order = Path.Combine(directory, "OrderId.generated.cs");
        string region = Path.Combine(directory, "Region.generated.cs");

        // Act
        DotNetBuildResult first = await workspace.BuildAsync(lifecycle, timeout.Token);

        // Assert
        first.ExitCode.ShouldBe(0, first.Output);
        File.ReadAllText(Path.Combine(obj, "evaluated.txt")).ShouldNotContain(".generated.cs");
        string compileItems = File.ReadAllText(Path.Combine(obj, "compiled.txt"));
        compileItems.ShouldContain("OrderId.generated.cs|true|true", Case.Sensitive);
        compileItems.ShouldContain("Region.generated.cs|true|true", Case.Sensitive);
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
        File.ReadAllText(Path.Combine(obj, "evaluated.txt")).ShouldNotContain(".generated.cs");
        File.GetLastWriteTimeUtc(order).ShouldBe(orderTime);
        File.GetLastWriteTimeUtc(region).ShouldBe(regionTime);

        string[] properties = ["SkipRegion=true"];
        DotNetBuildResult removed = await workspace.BuildAsync(lifecycle, properties, timeout.Token);
        removed.ExitCode.ShouldBe(0, removed.Output);
        File.Exists(region).ShouldBeFalse();
        File.GetLastWriteTimeUtc(order).ShouldBe(orderTime);
        File.ReadAllText(Path.Combine(obj, "compiled.txt")).ShouldNotContain("Region.generated.cs");

        // A file that simply survived Clean would not prove that regeneration ran.
        string source = File.ReadAllText(order);
        File.Delete(order);
        DotNetBuildResult clean = await workspace.GetTargetResultAsync(lifecycle, "Clean", properties, timeout.Token);
        clean.ExitCode.ShouldBe(0, clean.Output);
        File.ReadAllText(order).ShouldBe(source);
        File.Exists(region).ShouldBeFalse();
    }

    /// <summary>
    /// Verifies that Clean regenerates value types only in the two framework directories.
    /// </summary>
    /// <returns>A task that completes after checking all generated paths.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - Clean regenerates one value type per target framework only")]
    public async Task Clean_MultipleTargetFrameworks_GeneratesOnlyFrameworkSpecificSources()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(lifecycle);

        // Run the inner builds serially so a reusable worker cannot hold the redirected output open.
        DotNetBuildResult result = await workspace.GetTargetResultAsync(lifecycle, "Clean",
            ["MultiTarget=true", "SkipRegion=true", "BuildInParallel=false"], timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        string[] files = Directory.GetFiles(workspace.ProjectDirectory(lifecycle), "*.generated.cs", SearchOption.AllDirectories);
        files.Length.ShouldBe(2);
        foreach (string framework in new[] { "net11.0", "net10.0" })
        {
            files.ShouldContain(Path.Combine(GeneratedDirectory(workspace, lifecycle, framework), "OrderId.generated.cs"));
        }
    }

    /// <summary>
    /// Verifies that a design-time compile passes the generated sources to the editor.
    /// </summary>
    /// <returns>A task that completes after inspecting the compiler arguments.</returns>
    [Fact(DisplayName = "Cohesion Test [Sdk] - ValueType reaches the design-time compiler command line")]
    public async Task CoreCompile_DesignTimeBuild_ReturnsGeneratedSources()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var workspace = ConsumerWorkspace.Create(lifecycle);

        // Act
        DotNetBuildResult result = await workspace.GetTargetResultAsync(lifecycle, "CoreCompile",
            ["DesignTimeBuild=true", "SkipCompilerExecution=true", "ProvideCommandLineArgs=true"], timeout.Token);

        // Assert
        result.ExitCode.ShouldBe(0, result.Output);
        string path = Path.Combine(GeneratedDirectory(workspace, lifecycle), "OrderId.generated.cs");
        File.Exists(path).ShouldBeTrue(result.Output);
        using var document = JsonDocument.Parse(result.StandardOutput);
        document.RootElement.GetProperty("TargetResults").GetProperty("CoreCompile").GetProperty("Items")
            .EnumerateArray().Select(item => item.GetProperty("Identity").GetString()!.Trim('"'))
            .ShouldContain(path);
    }

    private static string GeneratedDirectory(ConsumerWorkspace workspace, string fixture, string framework = "net11.0") =>
        Path.Combine(workspace.ProjectDirectory(fixture), "obj", "Debug", framework, "Cohesion", "ValueTypes", "ValueObjects");
}

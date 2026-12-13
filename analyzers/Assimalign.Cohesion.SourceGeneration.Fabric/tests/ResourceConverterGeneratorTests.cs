using System;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Tests;

/// <summary>
/// Verifies automatic JSON converter discovery across provider and consumer assemblies.
/// </summary>
public sealed class ResourceConverterGeneratorTests
{
    private const string DisplayPrefix = "Cohesion Test [SourceGeneration.Fabric] - Resource converter: ";
    private const string Catalog = "Assimalign.Cohesion.Fabric.Generated.ResourceConverterCatalog";

    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.Preview);
    private static readonly MetadataReference[] _platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();

    private static readonly MetadataReference _fabric = MetadataReference.CreateFromFile(
        typeof(Assimalign.Cohesion.Fabric.Serialization.Json.ResourceJsonConverter<>).Assembly.Location);

    private static string WidgetProvider(string constructorAccess) => $$"""
        using System.Text.Json;
        using Assimalign.Cohesion.Fabric;
        using Assimalign.Cohesion.Fabric.Serialization.Json;

        internal sealed class WidgetResource(ResourceName name) : Resource(name, WidgetCategory)
        {
            internal static ResourceCategory WidgetCategory { get; } = new("widget-provider", "widget");
        }

        internal sealed class WidgetConverter : ResourceJsonConverter<WidgetResource>
        {
            {{constructorAccess}} WidgetConverter() { }
            public override ResourceCategory Category => WidgetResource.WidgetCategory;
            protected override WidgetResource CreateResource(ResourceName name) => new(name);
            protected override void ReadResourceProperties(ref Utf8JsonReader reader, WidgetResource resource, JsonSerializerOptions options)
                => reader.Skip();
            protected override void WriteResourceProperties(Utf8JsonWriter writer, WidgetResource resource, JsonSerializerOptions options)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
        }
        """;

    [Fact(DisplayName = DisplayPrefix + "Should discover an internal provider converter from a consumer with no provider type references")]
    public void Generate_WithProviderReference_ShouldKeepBothCatalogsInternal()
    {
        var provider = Generate(Compile("WidgetProvider", WidgetProvider("internal"), _fabric), out var providerRun);
        providerRun.Diagnostics.ShouldBeEmpty();
        provider.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        provider.Assembly.GetTypeByMetadataName(Catalog)!.DeclaredAccessibility.ShouldBe(Accessibility.Internal);

        using var image = new MemoryStream();
        provider.Emit(image, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(metadataOnly: true, includePrivateMembers: false)).Success.ShouldBeTrue();
        var reference = MetadataReference.CreateFromImage(image.ToArray());
        var consumer = Generate(Compile("AppHost", "internal class Host { }", _fabric, reference), out var consumerRun);

        consumerRun.Diagnostics.ShouldBeEmpty();
        consumer.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        consumer.Assembly.GetTypeByMetadataName(Catalog)!.DeclaredAccessibility.ShouldBe(Accessibility.Internal);
        consumerRun.GeneratedTrees.ShouldHaveSingleItem().GetText().ToString().ShouldContain("WidgetProvider");
    }

    [Fact(DisplayName = DisplayPrefix + "Should diagnose a converter the provider cannot construct")]
    public void Generate_WithoutAccessibleConstructor_ShouldReportDiagnostic()
    {
        Generate(Compile("WidgetProvider", WidgetProvider("private"), _fabric), out var run);

        run.Diagnostics.ShouldHaveSingleItem().Id.ShouldBe("COHFAB107");
        run.GeneratedTrees.ShouldBeEmpty();
    }

    private static CSharpCompilation Compile(string name, string source, params MetadataReference[] references) =>
        CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source, _parseOptions)], _platform.Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static Compilation Generate(Compilation input, out GeneratorDriverRunResult result)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ResourceConverterGenerator().AsSourceGenerator()], parseOptions: _parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out _);
        result = driver.GetRunResult();
        return output;
    }
}

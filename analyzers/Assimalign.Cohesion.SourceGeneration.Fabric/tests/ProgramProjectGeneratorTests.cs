using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using Assimalign.Cohesion.SourceGeneration.Fabric.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Tests;

/// <summary>
/// Verifies the project types generated for the program projects a build hands over as additional files.
/// </summary>
public sealed class ProgramProjectGeneratorTests
{
    private const string DisplayPrefix = "Cohesion Test [SourceGeneration.Fabric] - ProgramProject: ";

    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.Preview);

    private static readonly MetadataReference[] _references =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            // These compilations declare their own Fabric contracts in FabricModel.Source.
            .Where(path => Path.GetFileName(path) != "Assimalign.Cohesion.Fabric.dll")
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();

    [Fact(DisplayName = DisplayPrefix + "Should generate a project type with the path and assembly name the build handed over")]
    public void Generate_WithProgramProject_ShouldEmitItsProjectType()
    {
        // Arrange
        var project = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Contoso.Storefront");
        string usage = """
            internal static class Usage
            {
                internal static string Path => AppHost.Reader.Path<Projects.Storefront, Assimalign.Cohesion.Fabric.Web.WebResource>();
                internal static string? AssemblyName => AppHost.Reader.AssemblyName<Projects.Storefront, Assimalign.Cohesion.Fabric.Web.WebResource>();
            }
            """;

        // Act
        var result = Run([project], usage);

        // Assert
        string source = GeneratedCode(result);
        source.ShouldContain("internal static partial class Projects");
        source.ShouldContain("internal sealed class Storefront : global::Assimalign.Cohesion.Fabric.IProgramProject<global::Assimalign.Cohesion.Fabric.Web.WebResource>");
        source.ShouldContain("public static string Path => \"../Storefront/Storefront.csproj\";");
        source.ShouldContain("public static string? AssemblyName => \"Contoso.Storefront\";");
    }

    [Fact(DisplayName = DisplayPrefix + "Should leave the assembly name to the contract when the build names none")]
    public void Generate_WithoutAssemblyName_ShouldNotEmitAssemblyName()
    {
        // Arrange
        var project = new Project("/src/Orders/Orders.csproj", "Orders", "../Orders/Orders.csproj", AssemblyName: null);

        // Act
        var result = Run([project]);

        // Assert
        string source = GeneratedCode(result);
        source.ShouldContain("internal sealed class Orders :");
        source.ShouldNotContain("AssemblyName");
    }

    [Fact(DisplayName = DisplayPrefix + "Should fall back to the file's name when the build names no project or path")]
    public void Generate_WithoutNameOrPath_ShouldUseTheFileName()
    {
        // Arrange
        var project = new Project("/src/Orders/Orders.csproj", Name: null, Path: null, AssemblyName: null);

        // Act
        var result = Run([project]);

        // Assert
        string source = GeneratedCode(result);
        source.ShouldContain("internal sealed class Orders :");
        source.ShouldContain("public static string Path => \"Orders.csproj\";");
    }

    [Theory(DisplayName = DisplayPrefix + "Should turn a project name into an identifier")]
    [InlineData("Identity.Database", "Identity_Database")]
    [InlineData("my-app", "my_app")]
    [InlineData("9Lives", "_9Lives")]
    [InlineData("class", "@class")]
    [InlineData("Projects", "Projects_")]
    [InlineData("Programs", "Programs_")]
    public void Generate_WithProjectName_ShouldEmitAnIdentifier(string name, string identifier)
    {
        // Arrange
        var project = new Project($"/src/{name}/{name}.csproj", name, $"../{name}/{name}.csproj", name);

        // Act
        var result = Run([project]);

        // Assert
        GeneratedCode(result).ShouldContain($"internal sealed class {identifier} :");
    }

    [Fact(DisplayName = DisplayPrefix + "Should escape a path that holds a backslash")]
    public void Generate_WithBackslashPath_ShouldEscapeIt()
    {
        // Arrange
        var project = new Project(@"C:\src\Orders\Orders.csproj", "Orders", @"..\Orders\Orders.csproj", "Orders");

        // Act
        var result = Run([project]);

        // Assert
        GeneratedCode(result).ShouldContain(@"public static string Path => ""..\\Orders\\Orders.csproj"";");
    }

    [Fact(DisplayName = DisplayPrefix + "Should generate a project type for a resource type the project itself declares")]
    public void Generate_WithInternalResourceType_ShouldEmitItsProjectType()
    {
        // Arrange
        var project = new Project("/src/Local/Local.csproj", "Local", "../Local/Local.csproj", "Local", "AppHost.LocalResource");

        // Act
        var result = Run([project]);

        // Assert
        GeneratedCode(result).ShouldContain("internal sealed class Local : global::Assimalign.Cohesion.Fabric.IProgramProject<global::AppHost.LocalResource>");
    }

    [Fact(DisplayName = DisplayPrefix + "Should emit the same source whatever order the build hands the projects over in")]
    public void Generate_WithProjectsInAnyOrder_ShouldEmitTheSameSource()
    {
        // Arrange
        var storefront = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Storefront");
        var orders = new Project("/src/Orders/Orders.csproj", "Orders", "../Orders/Orders.csproj", "Orders");

        // Act
        string first = GeneratedCode(Run([storefront, orders]));
        string second = GeneratedCode(Run([orders, storefront]));

        // Assert
        second.ShouldBe(first);
        first.IndexOf("class Orders", StringComparison.Ordinal).ShouldBeLessThan(first.IndexOf("class Storefront", StringComparison.Ordinal));
    }

    [Theory(DisplayName = DisplayPrefix + "Should warn and generate nothing for a resource type the project cannot use")]
    [InlineData("Contoso.Missing.Resource")]
    [InlineData("Assimalign.Cohesion.Fabric.NotAResource")]
    [InlineData("Assimalign.Cohesion.Fabric.GenericResource`1")]
    [InlineData("Assimalign.Cohesion.Fabric.IProgramProject`1")]
    public void Generate_WithUnusableResourceType_ShouldReportAndSkipTheProject(string resourceType)
    {
        // Arrange
        var project = new Project("/src/Orders/Orders.csproj", "Orders", "../Orders/Orders.csproj", "Orders", resourceType);

        // Act
        var result = Run([project]);

        // Assert
        var diagnostic = result.Run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("COHFAB105");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().ShouldContain("'Orders'");
        diagnostic.GetMessage().ShouldContain($"'{resourceType}'");
        diagnostic.Location.GetLineSpan().Path.ShouldBe("/src/Orders/Orders.csproj");
        result.Run.GeneratedTrees.ShouldBeEmpty();
    }

    [Fact(DisplayName = DisplayPrefix + "Should keep the usable projects when one names an unusable resource type")]
    public void Generate_WithOneUnusableResourceType_ShouldEmitTheOthers()
    {
        // Arrange
        var orders = new Project("/src/Orders/Orders.csproj", "Orders", "../Orders/Orders.csproj", "Orders", "Contoso.Missing.Resource");
        var storefront = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Storefront");

        // Act
        var result = Run([orders, storefront]);

        // Assert
        result.Run.Diagnostics.ShouldHaveSingleItem().Id.ShouldBe("COHFAB105");
        string source = result.Run.GeneratedTrees.ShouldHaveSingleItem().GetText().ToString();
        source.ShouldContain("internal sealed class Storefront :");
        source.ShouldNotContain("class Orders");
    }

    [Fact(DisplayName = DisplayPrefix + "Should refuse the second of two projects that share a project type name")]
    public void Generate_WithTwoProjectsOfOneTypeName_ShouldReportTheSecond()
    {
        // Arrange
        var dotted = new Project("/src/My.App/My.App.csproj", "My.App", "../My.App/My.App.csproj", "My.App");
        var underscored = new Project("/src/My_App/My_App.csproj", "My_App", "../My_App/My_App.csproj", "My_App");

        // Act
        var result = Run([underscored, dotted]);

        // Assert
        var diagnostic = result.Run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("COHFAB106");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("'My_App'");
        diagnostic.GetMessage().ShouldContain("'Projects.My_App'");
        diagnostic.Location.GetLineSpan().Path.ShouldBe("/src/My_App/My_App.csproj");
        string source = result.Run.GeneratedTrees.ShouldHaveSingleItem().GetText().ToString();
        source.ShouldContain("public static string Path => \"../My.App/My.App.csproj\";");
        source.ShouldNotContain("../My_App/My_App.csproj");
    }

    [Theory(DisplayName = DisplayPrefix + "Should add callable entries for program bridges in referenced assemblies")]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void Generate_WithProgramMetadata_ShouldMapOnlyAReferencedBridge(bool referenceAssembly, bool hasBridge, bool hasEntry)
    {
        var project = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Contoso.Store-front");
        const string bridgeSource = """
            namespace Assimalign.Cohesion.Generated.Contoso.Store_front;

            public static class ProgramBridge
            {
                public static System.Threading.Tasks.Task<int> RunTierAsync(string? tier, string[] args)
                    => System.Threading.Tasks.Task.FromResult(0);
            }
            """;
        var program = Compile(hasBridge ? bridgeSource : "public static class Storefront { }")
            .WithAssemblyName("Contoso.Store-front");
        string source = GeneratedCode(Run([project],
            "internal static class Usage { internal static int Count => Projects.Programs.Count; }",
            program: referenceAssembly ? program.ToMetadataReference() : null));

        source.ShouldContain("public static string Path => \"../Storefront/Storefront.csproj\";");
        const string entry = "[Storefront.Path] = global::Assimalign.Cohesion.Generated.Contoso.Store_front.ProgramBridge.RunTierAsync,";
        if (hasEntry)
        {
            source.ShouldContain(entry);
        }
        else
        {
            source.ShouldNotContain(entry);
        }
    }

    [Fact(DisplayName = DisplayPrefix + "Should ignore an additional file that names no resource type")]
    public void Generate_WithOrdinaryAdditionalFile_ShouldEmitNothing()
    {
        // Arrange
        var file = new Project("/src/AppHost/appsettings.json", "appsettings", "appsettings.json", AssemblyName: null, ResourceType: null);

        // Act
        var result = Run([file]);

        // Assert
        result.Run.Diagnostics.ShouldBeEmpty();
        result.Run.GeneratedTrees.ShouldBeEmpty();
    }

    [Fact(DisplayName = DisplayPrefix + "Should emit nothing in a project that does not reference the fabric contracts")]
    public void Generate_WithoutTheContract_ShouldEmitNothing()
    {
        // Arrange
        var project = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Storefront");

        // Act
        var result = Run([project], model: "internal static class Empty { }");

        // Assert
        result.Run.Diagnostics.ShouldBeEmpty();
        result.Run.GeneratedTrees.ShouldBeEmpty();
    }

    [Fact(DisplayName = DisplayPrefix + "Should not run again when nothing it reads has changed")]
    public void Generate_WithUnchangedInputs_ShouldReuseItsOutput()
    {
        // Arrange
        var project = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Storefront");
        var options = new TestOptionsProvider([project]);
        var compilation = Compile(FabricModel.Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ProgramProjectGenerator().AsSourceGenerator()],
            options.Files,
            _parseOptions,
            options,
            new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);

        // Act
        var unrelated = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("internal static class Unrelated { }", _parseOptions));
        var result = driver.RunGenerators(unrelated).GetRunResult().Results.ShouldHaveSingleItem();

        // Assert
        var outputs = result.TrackedOutputSteps.SelectMany(static step => step.Value)
            .SelectMany(static step => step.Outputs)
            .ToArray();
        outputs.ShouldNotBeEmpty();
        outputs.ShouldAllBe(static output => output.Reason == IncrementalStepRunReason.Cached || output.Reason == IncrementalStepRunReason.Unchanged);
    }

    [Fact(DisplayName = DisplayPrefix + "Should compile the runner when both image and application types are visible")]
    public void Generate_WithImagesAndApplicationContracts_ShouldCompileTheRunner()
    {
        var project = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Storefront");
        const string projectFile = "/src/app host/AppHost.csproj";
        const string usage = """
            internal static class Usage
            {
                internal static Assimalign.Cohesion.Fabric.IApplicationRunner Decorate(
                    Assimalign.Cohesion.Fabric.IApplicationRunner inner)
                    => Projects.WithImages(inner, new Assimalign.Cohesion.Fabric.ProgramImages { Registry = "registry.example/team" });

                internal static Assimalign.Cohesion.Fabric.IApplicationRunner UseDefaults(
                    Assimalign.Cohesion.Fabric.IApplicationRunner inner)
                    => Projects.WithImages(inner);
            }
            """;
        var result = Run([project], usage,
            model: FabricModel.Source + FabricModel.ProgramImages + FabricModel.ApplicationRunner, projectFile: projectFile);

        result.Run.Diagnostics.ShouldBeEmpty();
        result.Output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning).ShouldBeEmpty();
        var sources = result.Run.Results.ShouldHaveSingleItem().GeneratedSources;
        sources.Length.ShouldBe(2);
        sources.Single(static source => source.HintName == "Projects.g.cs").SourceText.ToString().ShouldBe(GeneratedCode(Run([project])));
        string images = sources.Single(static source => source.HintName == "Projects.Images.g.cs").SourceText.ToString();
        images.ShouldContain("WithImages(");
        images.ShouldContain("if (images.ImagesFile is null && images.ProjectFile is null)");
        images.ShouldContain($$"""images with { ProjectFile = "{{projectFile}}" }""");
    }

    [Fact(DisplayName = DisplayPrefix + "Should preserve project output when the application contract is absent")]
    public void Generate_WithoutApplicationContract_ShouldKeepTheProjectOutput()
    {
        var project = new Project("/src/Storefront/Storefront.csproj", "Storefront", "../Storefront/Storefront.csproj", "Storefront");
        var result = Run([project], model: FabricModel.Source + FabricModel.ProgramImages, projectFile: "/src/AppHost.csproj");

        GeneratedCode(result).ShouldBe(GeneratedCode(Run([project])));
    }

    [Fact(DisplayName = DisplayPrefix + "Should suffix the reserved WithImages project name")]
    public void Generate_WithWithImagesProject_ShouldSuffixTheTypeName()
    {
        var project = new Project("/src/WithImages.csproj", "WithImages", "../WithImages.csproj", "WithImages");
        var result = Run([project], model: FabricModel.Source + FabricModel.ProgramImages + FabricModel.ApplicationRunner);

        result.Output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning).ShouldBeEmpty();
        result.Run.Results.ShouldHaveSingleItem().GeneratedSources.Single(static source => source.HintName == "Projects.g.cs")
            .SourceText.ToString().ShouldContain("internal sealed class WithImages_");
    }

    private static (Compilation Output, GeneratorDriverRunResult Run) Run(
        Project[] projects, string? usage = null, string model = FabricModel.Source, MetadataReference? program = null,
        string? projectFile = null)
    {
        var compilation = Compile(usage is null ? [model] : [model, usage]);
        if (program is not null)
        {
            compilation = compilation.AddReferences(program);
        }
        var options = new TestOptionsProvider(projects, projectFile);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ProgramProjectGenerator().AsSourceGenerator()], options.Files, _parseOptions, options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (output, driver.GetRunResult());
    }

    private static CSharpCompilation Compile(params string[] sources)
        => CSharpCompilation.Create(
            "AppHost",
            sources.Select(source => CSharpSyntaxTree.ParseText(source, _parseOptions)),
            _references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static string GeneratedCode((Compilation Output, GeneratorDriverRunResult Run) result)
    {
        result.Run.Diagnostics.ShouldBeEmpty();
        result.Output.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning).ShouldBeEmpty();
        return result.Run.GeneratedTrees.ShouldHaveSingleItem().GetText().ToString();
    }

    private sealed record Project(string File, string? Name, string? Path, string? AssemblyName, string? ResourceType = FabricModel.WebResource);

    private sealed class TestFile(string path) : AdditionalText
    {
        public override string Path => path;

        // The generator reads the metadata only, so a read of the file fails the test.
        public override SourceText? GetText(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException($"The generator read '{path}'.");
    }

    private sealed class TestOptionsProvider : AnalyzerConfigOptionsProvider
    {
        private static readonly AnalyzerConfigOptions _empty = new TestOptions(new Dictionary<string, string>());

        private readonly Dictionary<string, AnalyzerConfigOptions> _files = new(StringComparer.Ordinal);

        internal TestOptionsProvider(Project[] projects, string? projectFile = null)
        {
            GlobalOptions = projectFile is null ? _empty : new TestOptions(new Dictionary<string, string>
            {
                ["build_property.CohesionAppHostProjectFile"] = projectFile,
            });
            var files = new List<AdditionalText>();
            foreach (var project in projects)
            {
                var values = new Dictionary<string, string>();
                Add(values, "CohesionProgramName", project.Name);
                Add(values, "CohesionProgramPath", project.Path);
                Add(values, "CohesionProgramAssemblyName", project.AssemblyName);
                Add(values, "CohesionProgramResourceType", project.ResourceType);
                _files.Add(project.File, new TestOptions(values));
                files.Add(new TestFile(project.File));
            }

            Files = files;
        }

        internal IReadOnlyList<AdditionalText> Files { get; }

        public override AnalyzerConfigOptions GlobalOptions { get; }

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _files[textFile.Path];

        // The build writes an empty value for metadata an item does not carry.
        private static void Add(Dictionary<string, string> values, string name, string? value)
            => values["build_metadata.AdditionalFiles." + name] = value ?? "";
    }

    private sealed class TestOptions(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}

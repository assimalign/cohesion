using System.Linq;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.SourceGeneration.Database.Tests;

/// <summary>
/// Compiles uses of the query constants against files and metadata supplied in memory.
/// </summary>
public sealed class QueryFileGeneratorTests
{
    private const string displayPrefix = "Cohesion Test [SourceGeneration.Database] - QueryFile: ";
    private static readonly MetadataReference _core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);

    [Theory(DisplayName = displayPrefix + "Should turn the logical path into a constant name")]
    [InlineData("Changes/FullName.csql", "Changes.FullName")]
    [InlineData(@"Changes\Users.rollback.csql", "Changes.Users_rollback")]
    [InlineData("01-Start/0001_initial.csql", "_01_Start._0001_initial")]
    [InlineData("class/return.csql", "@class.@return")]
    [InlineData("Changes/Changes.csql", "Changes.Changes_")]
    [InlineData("class/class/class.csql", "@class.class_.@class")]
    [InlineData("class/class/class_.csql", "@class.class_.class__")]
    [InlineData("changes/seed.csql", "changes.seed")]
    [InlineData("file/record.csql", "@file.record")]
    [InlineData("SqlFiles.csql", "SqlFiles_")]
    [InlineData("SqlFiles/Init.csql", "SqlFiles_.Init")]
    [InlineData("Equals.csql", "Equals")]
    [InlineData("ToString/Equals.csql", "ToString.Equals")]
    public void Generate_WithLogicalPath_ShouldCompileItsName(string path, string name)
    {
        // Arrange
        var file = new TestFile(path, physicalPath: @"C:\src\shared\Other.csql");

        // Act
        var result = Run([file], $"internal static class Use {{ internal const string Sql = SqlFiles.{name}; }}");

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        string source = result.GeneratedTrees.ShouldHaveSingleItem().ToString();
        source.ShouldContain("internal static partial class SqlFiles", Case.Sensitive);
        source.ShouldContain($"The SQL text of <c>{path.Replace('\\', '/')}</c>.", Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should compile the same path in all three languages")]
    public void Generate_WithMatchingPaths_ShouldEmitOneSourcePerLanguage()
    {
        // Arrange
        TestFile[] files =
        [
            new("Queries/Find.csql", "SELECT 1;"),
            new("Queries/Find.coql", "SELECT * FROM Users;"),
            new("Queries/Find.cgql", "MATCH (u:User) RETURN u;"),
        ];

        // Act
        var result = Run(files, """
            internal static class Use
            {
                internal const string All = SqlFiles.Queries.Find + OqlFiles.Queries.Find + GqlFiles.Queries.Find;
            }
            """, out var output);

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        var sources = result.Results.ShouldHaveSingleItem().GeneratedSources.ToDictionary(source => source.HintName);
        sources.Count.ShouldBe(3);
        sources["SqlFiles.g.cs"].SourceText.ToString().ShouldContain("The SQL text of <c>Queries/Find.csql</c>", Case.Sensitive);
        sources["OqlFiles.g.cs"].SourceText.ToString().ShouldContain("The OQL text of <c>Queries/Find.coql</c>", Case.Sensitive);
        sources["GqlFiles.g.cs"].SourceText.ToString().ShouldContain("The GQL text of <c>Queries/Find.cgql</c>", Case.Sensitive);
        var field = output.GetTypeByMetadataName("Use")!.GetMembers("All").Single().ShouldBeAssignableTo<IFieldSymbol>()!;
        field.ConstantValue.ShouldBe("SELECT 1;SELECT * FROM Users;MATCH (u:User) RETURN u;");
    }

    [Fact(DisplayName = displayPrefix + "Should use the physical extension for the language and the link for the name")]
    public void Generate_WithLinkedOqlFile_ShouldEscapeItsRootNameAndEmitOnlyOql()
    {
        // Arrange
        var file = new TestFile("OqlFiles/Find.cgql", physicalPath: "/shared/Other.COQL");

        // Act
        var result = Run([file], "internal static class Use { internal const string Query = OqlFiles.OqlFiles_.Find; }");

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        string source = result.GeneratedTrees.ShouldHaveSingleItem().ToString();
        source.ShouldContain("The OQL text of <c>OqlFiles/Find.cgql</c>.", Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should preserve the SQL apart from CRLF and CR")]
    public void Generate_WithSpecialCharacters_ShouldPreserveTheConstantValue()
    {
        // Arrange
        var file = new TestFile("A&B.csql", "  SELECT '\"x\\y{0}\"';\r\n-- end\r\n\r  \n");

        // Act
        var result = Run([file], "internal static class Use { internal const string Sql = SqlFiles.A_B; }", out var output);

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.GeneratedTrees.ShouldHaveSingleItem().ToString().ShouldContain("<c>A&amp;B.csql</c>", Case.Sensitive);
        var field = output.GetTypeByMetadataName("Use")!.GetMembers("Sql").Single().ShouldBeAssignableTo<IFieldSymbol>()!;
        field.ConstantValue.ShouldBe("  SELECT '\"x\\y{0}\"';\n-- end\n\n  \n");
    }

    [Fact(DisplayName = displayPrefix + "Should merge folders with the same identifier regardless of input order")]
    public void Generate_WithEquivalentFolders_ShouldShareOneClassInStableOrder()
    {
        // Arrange
        var first = new TestFile("My.App/One.csql");
        var second = new TestFile("My-App/Two.csql");
        const string usage = "internal static class Use { internal const string Sql = SqlFiles.My_App.One + SqlFiles.My_App.Two; }";

        // Act
        var forward = Run([first, second], usage);
        var reverse = Run([second, first], usage);

        // Assert
        forward.Diagnostics.ShouldBeEmpty();
        reverse.Diagnostics.ShouldBeEmpty();
        string source = forward.GeneratedTrees.ShouldHaveSingleItem().ToString();
        source.ShouldBe(reverse.GeneratedTrees.ShouldHaveSingleItem().ToString());
        source.Split("internal static partial class My_App").Length.ShouldBe(2);
    }

    [Theory(DisplayName = displayPrefix + "Should report both conflicting paths and keep other constants")]
    [InlineData("V.1.csql", "V_1.csql", "SqlFiles.V_1", "SQL")]
    [InlineData("Changes/One.csql", "Changes.csql", "SqlFiles.Changes.One", "SQL")]
    [InlineData("V.1.COQL", "V_1.coql", "OqlFiles.V_1", "OQL")]
    [InlineData("Changes/One.cgql", "Changes.cgql", "GqlFiles.Changes.One", "GQL")]
    public void Generate_WithNameCollision_ShouldKeepTheFirstFileOrFolder(string kept, string rejected, string name, string language)
    {
        // Arrange
        var files = new[] { new TestFile(rejected), new TestFile(kept), new TestFile("Other.csql") };

        // Act
        var result = Run(files, $"internal static class Use {{ internal const string Query = {name} + SqlFiles.Other; }}");

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("COHDB0001");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.GetLineSpan().Path.ShouldBe(files[0].Path);
        diagnostic.GetMessage().ShouldContain(language + " files", Case.Sensitive);
        diagnostic.GetMessage().ShouldContain(kept, Case.Sensitive);
        diagnostic.GetMessage().ShouldContain(rejected, Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should identify both files when their links match")]
    public void Generate_WithDuplicateLinks_ShouldReportPhysicalPaths()
    {
        // Arrange
        var first = new TestFile("Seed.csql", physicalPath: "/project/First.csql");
        var second = new TestFile("Seed.csql", physicalPath: "/shared/Second.csql");

        // Act
        var result = Run([second, first], "internal static class Use { internal const string Sql = SqlFiles.Seed; }");

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("COHDB0001");
        diagnostic.Location.GetLineSpan().Path.ShouldBe(second.Path);
        diagnostic.GetMessage().ShouldContain(first.Path, Case.Sensitive);
        diagnostic.GetMessage().ShouldContain(second.Path, Case.Sensitive);
    }

    [Theory(DisplayName = displayPrefix + "Should emit nothing without a query item")]
    [InlineData(true)]
    [InlineData(false)]
    public void Generate_WithoutQueryItems_ShouldEmitNothing(bool unrelatedFile)
    {
        // Arrange
        TestFile[] files = unrelatedFile ? [new TestFile("", physicalPath: "/project/Other.csql")] : [];

        // Act
        var result = Run(files, "");

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.GeneratedTrees.ShouldBeEmpty();
    }

    [Fact(DisplayName = displayPrefix + "Should reuse the output after an edit to C#")]
    public void Generate_AfterCSharpEdit_ShouldReuseOutput()
    {
        // Arrange
        var compilation = Compile("internal class Before { }");
        var driver = CreateDriver([new TestFile("Seed.csql")]).RunGenerators(compilation);

        // Act
        var edited = compilation.ReplaceSyntaxTree(compilation.SyntaxTrees.Single(), CSharpSyntaxTree.ParseText("internal class After { }"));
        var result = driver.RunGenerators(edited).GetRunResult().Results.ShouldHaveSingleItem();

        // Assert
        var outputs = result.TrackedOutputSteps.Values.SelectMany(static steps => steps).SelectMany(static step => step.Outputs).ToArray();
        outputs.ShouldNotBeEmpty();
        outputs.ShouldAllBe(static output => output.Reason == IncrementalStepRunReason.Cached);
    }

    [Theory(DisplayName = displayPrefix + "Should keep both other languages cached after a query edit")]
    [InlineData("Find.csql", "SqlFiles.g.cs")]
    [InlineData("Find.coql", "OqlFiles.g.cs")]
    [InlineData("Find.cgql", "GqlFiles.g.cs")]
    public void Generate_AfterQueryEdit_ShouldOnlyRegenerateItsLanguage(string path, string hint)
    {
        // Arrange
        TestFile[] files = [new("Find.csql"), new("Find.coql"), new("Find.cgql")];
        var compilation = Compile("");
        var driver = CreateDriver(files).RunGenerators(compilation);
        var original = files.Single(file => file.Path == "/project/" + path);

        // Act
        var edited = driver.ReplaceAdditionalText(original, new TestFile(path, "-- edited"));
        var result = edited.RunGenerators(compilation).GetRunResult().Results.ShouldHaveSingleItem();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.GeneratedSources.Single(source => source.HintName == hint).SourceText.ToString().ShouldContain("-- edited", Case.Sensitive);
        var outputs = result.TrackedOutputSteps.Values.SelectMany(static steps => steps).SelectMany(static step => step.Outputs);
        outputs.Count(static output => output.Reason == IncrementalStepRunReason.Cached).ShouldBe(2);
    }

    private static CSharpCompilation Compile(string usage)
        => CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText(usage)], [_core],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, warningLevel: 9999));

    private static GeneratorDriver CreateDriver(TestFile[] files)
        => CSharpGeneratorDriver.Create([new QueryFileGenerator().AsSourceGenerator()], files,
            optionsProvider: new TestOptionsProvider(),
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

    private static GeneratorDriverRunResult Run(TestFile[] files, string usage)
        => Run(files, usage, out _);

    private static GeneratorDriverRunResult Run(TestFile[] files, string usage, out Compilation output)
    {
        var driver = CreateDriver(files).RunGeneratorsAndUpdateCompilation(Compile(usage), out output, out _);
        output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning).ShouldBeEmpty();
        return driver.GetRunResult();
    }

    private sealed class TestFile : AdditionalText
    {
        private readonly SourceText _text;

        internal TestFile(string path, string text = "SELECT 1;", string? physicalPath = null)
        {
            Path = physicalPath ?? "/project/" + path;
            Options = new TestOptions(path);
            _text = SourceText.From(text);
        }

        internal AnalyzerConfigOptions Options { get; }
        public override string Path { get; }
        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }

    private sealed class TestOptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new TestOptions("");
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => ((TestFile)textFile).Options;
    }

    private sealed class TestOptions : AnalyzerConfigOptions
    {
        private readonly string _path;

        internal TestOptions(string path) => _path = path;

        public override bool TryGetValue(string key, out string value)
        {
            value = _path;
            return key == "build_metadata.AdditionalFiles.CohesionQueryFilePath";
        }
    }
}

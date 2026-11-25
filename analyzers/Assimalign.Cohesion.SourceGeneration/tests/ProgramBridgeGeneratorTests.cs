using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.SourceGeneration.Tests;

public class ProgramBridgeGeneratorTests
{
    private const string DisplayPrefix = "Cohesion Test [SourceGeneration] - ProgramBridge: ";
    private const string ProjectPath = "TestProgram.csproj";
    private const string TopLevel = "return args.Length;";

    private static readonly MetadataReference[] _references =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();

    [Fact(DisplayName = DisplayPrefix + "Should emit a case for each named tier and the primary entry")]
    public void Generate_MultipleTiers_ShouldEmitDirectCalls()
    {
        // Arrange
        string source = TopLevel + """

            namespace TestProgram
            {
                using System.Threading.Tasks;

                public static class Entries
                {
                    public static Task<int> Run(string[] args) => Task.FromResult(args.Length);
                    public static Task<int> Run(string arg) => Task.FromResult(-1);

                    public static class Nested
                    {
                        public static Task<int> Run(string[] args) => Task.FromResult(2);
                    }
                }
            }
            """;

        // Act
        var result = Run(source, [("worker", "TestProgram.Entries.Run"), ("indexer", "TestProgram.Entries.Nested.Run")]);

        // Assert
        string bridge = GeneratedCode(result);
        bridge.ShouldContain("\"worker\" => global::TestProgram.Entries.@Run(args)");
        bridge.ShouldContain("\"indexer\" => global::TestProgram.Entries.Nested.@Run(args)");
        bridge.ShouldContain("null or \"\" => RunPrimaryAsync(args)");
        bridge.ShouldContain("UnsafeAccessorKind.StaticMethod, Name = \"<Main>$\"");
    }

    [Theory(DisplayName = DisplayPrefix + "Should adapt the supported primary Main signatures")]
    [InlineData("System.Console.WriteLine(args.Length);", "return global::System.Threading.Tasks.Task.FromResult(0);")]
    [InlineData("return args.Length;", "return global::System.Threading.Tasks.Task.FromResult(CallMain(default, args));")]
    [InlineData("await System.Threading.Tasks.Task.Yield();", "await CallMain(default, args).ConfigureAwait(false);")]
    [InlineData("await System.Threading.Tasks.Task.Yield(); return 1;", "return CallMain(default, args);")]
    [InlineData("public static class Entry { public static int Main() => 9; }", "return global::System.Threading.Tasks.Task.FromResult(global::Entry.@Main());")]
    [InlineData("public static class Entry { private static int Main() => 9; }", "UnsafeAccessorType(\"Entry, TestProgram\")")]
    public void Generate_PrimaryOnly_ShouldAdaptMain(string source, string expected)
    {
        // Act
        var result = Run(source, [], enablePrimary: true);

        // Assert
        GeneratedCode(result).ShouldContain(expected);
    }

    [Theory(DisplayName = DisplayPrefix + "Should report COHTIER0001 for a malformed tier entry")]
    [InlineData("Missing.Run", "")]
    [InlineData("Run", "")]
    [InlineData(".Entries.Run", "")]
    [InlineData("", "")]
    [InlineData("Entries.Run", "public static Task<int> Other(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "internal static Task<int> Run(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public Task<int> Run(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task Run(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<string> Run(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static int Run(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int>? Run(string[] args) => null;")]
    [InlineData("Entries.Run", "public static Task<int> Run() => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int> Run(string[] args, int count = 0) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int> Run(int[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int> Run(string[,] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int> Run(ref string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int> Run(string[] args, __arglist) => throw null!;")]
    [InlineData("Entries.Run", "public static ref Task<int> Run(string[] args) => throw null!;")]
    [InlineData("Entries.Run", "public static Task<int> Run<T>(string[] args) => throw null!;")]
    public void Generate_InvalidEntry_ShouldReportDiagnostic(string entry, string declaration)
    {
        // Arrange
        string source = $"using System.Threading.Tasks; {TopLevel} public class Entries {{ {declaration} }}";

        // Act
        var result = Run(source, [("worker", entry)]);

        // Assert
        var diagnostic = result.Run.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("COHTIER0001");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.GetLineSpan().Path.ShouldBe(ProjectPath);
        diagnostic.GetMessage().ShouldContain($"entry '{entry}'");
        result.Run.GeneratedTrees.ShouldHaveSingleItem().GetText().ToString().ShouldNotContain("\"worker\" =>");
        AssertCompiles(result.Output);
    }

    [Fact(DisplayName = DisplayPrefix + "Should ignore unrelated additional files and leave an unconfigured program alone")]
    public void Generate_UnconfiguredProgram_ShouldEmitNothing()
    {
        // Act
        var result = Run(TopLevel, []);

        // Assert
        result.Run.Diagnostics.ShouldBeEmpty();
        result.Run.GeneratedTrees.ShouldBeEmpty();
        AssertCompiles(result.Output);
    }

    private static (Compilation Output, GeneratorDriverRunResult Run) Run(
        string source, (string Name, string Entry)[] tiers, bool enablePrimary = false)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create("TestProgram", [CSharpSyntaxTree.ParseText(source, parseOptions)],
            _references, new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

        var options = new TestOptionsProvider(enablePrimary);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ProgramBridgeGenerator().AsSourceGenerator()], options.AddFiles(tiers), parseOptions, options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (output, driver.GetRunResult());
    }

    private static string GeneratedCode((Compilation Output, GeneratorDriverRunResult Run) result)
    {
        result.Run.Diagnostics.ShouldBeEmpty();
        AssertCompiles(result.Output);
        return result.Run.GeneratedTrees.ShouldHaveSingleItem().GetText().ToString();
    }

    private static void AssertCompiles(Compilation output)
        => output.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning).ShouldBeEmpty();

    private sealed class TestFile(string path) : AdditionalText
    {
        public override string Path => path;

        public override SourceText? GetText(CancellationToken cancellationToken = default) => null;
    }

    private sealed class TestOptionsProvider(bool enablePrimary) : AnalyzerConfigOptionsProvider
    {
        private readonly Dictionary<string, AnalyzerConfigOptions> _files = new(StringComparer.Ordinal);
        private static readonly AnalyzerConfigOptions _empty = new TestOptions(new Dictionary<string, string>());

        public override AnalyzerConfigOptions GlobalOptions { get; } =
            new TestOptions(new Dictionary<string, string> { ["build_property.CohesionGenerateProgramBridge"] = enablePrimary.ToString() });

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _files[textFile.Path];

        internal IEnumerable<AdditionalText> AddFiles((string Name, string Entry)[] tiers)
        {
            _files.Add(".editorconfig", new TestOptions(new Dictionary<string, string>
            {
                ["build_metadata.AdditionalFiles.CohesionTierProject"] = "",
                ["build_metadata.AdditionalFiles.CohesionTierName"] = "",
                ["build_metadata.AdditionalFiles.Entry"] = "",
            }));
            yield return new TestFile(".editorconfig");

            foreach (var (name, entry) in tiers)
            {
                string path = $"obj/{_files.Count}.tier";
                _files.Add(path, new TestOptions(new Dictionary<string, string>
                {
                    ["build_metadata.AdditionalFiles.CohesionTierProject"] = ProjectPath,
                    ["build_metadata.AdditionalFiles.CohesionTierName"] = name,
                    ["build_metadata.AdditionalFiles.Entry"] = entry,
                }));
                yield return new TestFile(path);
            }
        }
    }

    private sealed class TestOptions(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}

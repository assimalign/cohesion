using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Tests;

/// <summary>Tests AppHost spellings against a minimal model of the Fabric authoring surface.</summary>
public sealed class FabricAuthoringAnalyzerTests
{
    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.CSharp14);
    private static readonly CSharpCompilation _compilation = CSharpCompilation.Create(
        "AppHost",
        [CSharpSyntaxTree.ParseText(FabricModel.Source, _parseOptions, "Fabric.cs")],
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)),
        new CSharpCompilationOptions(OutputKind.ConsoleApplication));

    /// <summary>Checks the severity and source span of each refused spelling alongside a compiler error.</summary>
    [Theory(DisplayName = "Cohesion Test [Fabric analyzer] - Invalid AppHost spellings should report the matching diagnostic")]
    [InlineData("var d = new Example { Settings = { [\"x\"] = 1 } };", "COHFAB101", "Settings")]
    [InlineData("var d = new Example { Settings = { } };", "COHFAB101", "Settings")]
    [InlineData("var d = new Example { Options = { Value = 1 } };", "COHFAB101", "Options")]
    [InlineData("var d = new Example(); var x = d.Settings;", "COHFAB101", "Settings")]
    [InlineData("var d = new Example(); var x = d?.Settings;", "COHFAB101", "Settings")]
    [InlineData("var d = new Example(); d.Settings[\"x\"] = 1;", "COHFAB101", "Settings")]
    [InlineData("var d = new Example(); d.Count += 1;", "COHFAB101", "Count")]
    [InlineData("var d = new Example(); d.Count++;", "COHFAB101", "Count")]
    [InlineData("var d = new Example(); d.Chained ??= new();", "COHFAB101", "Chained")]
    [InlineData("var m = new DeclarationMap<Ignition> { [\"k\"] = { Value = 1 } };", "COHFAB101", "[\"k\"]")]
    [InlineData("var m = new Settings(); var x = m[\"k\"];", "COHFAB101", "[\"k\"]")]
    [InlineData("var d = new WorkloadHatch { Ignition = { Value = 1 } };", "COHFAB101", "Ignition")]
    [InlineData("var d = new Example { List = new() };", "COHFAB102", "List")]
    [InlineData("var d = new DeclarationList<int>(1);", "COHFAB102", "new DeclarationList<int>(1)")]
    [InlineData("var d = new Example { List = new List<int>() };", "COHFAB102", "List")]
    [InlineData("var d = new Example { List = new[] { 1 } };", "COHFAB102", "List")]
    [InlineData("var d = new Example { Settings = [] };", "COHFAB102", "Settings")]
    [InlineData("DeclarationMap<int> map = [1];", "COHFAB102", "[1]")]
    [InlineData("Accept(value: new List<int>()); static void Accept(DeclarationList<int> value) { }", "COHFAB102", "new List<int>()")]
    [InlineData("Accept([]); static void Accept(Settings value) { }", "COHFAB102", "[]")]
    [InlineData("static DeclarationList<int> Copy(int[] values) => values;", "COHFAB102", "values")]
    [InlineData("static DeclarationList<int> Copy(int[] values) { return values; }", "COHFAB102", "values")]
    [InlineData("System.Func<int[], DeclarationList<int>> copy = values => values;", "COHFAB102", "values")]
    [InlineData("IFabricApplicationBuilder app = null!; app.Add(\"name\", new());", "COHFAB103", "Add")]
    [InlineData("IFabricApplicationBuilder app = null!; app?.Add(declaration: new object(), name: \"name\");", "COHFAB103", "Add")]
    [InlineData("var section = new KubernetesSection(); var x = section.InProcess;", "COHFAB103", "InProcess")]
    [InlineData("FabricApplicationTargetSection section = new KubernetesSection(); var x = section.Kubernetes;", "COHFAB103", "Kubernetes")]
    [InlineData("var section = new KubernetesSection(); var x = section.Offsite;", "COHFAB103", "Offsite")]
    [InlineData("var section = new KubernetesSection(); section.AddExposure(\"name\", new());", "COHFAB103", "AddExposure")]
    [InlineData("IFabricApplicationBuilder app = null!; app.AddNetworkPolicy(\"name\", new());", "COHFAB103", "AddNetworkPolicy")]
    [InlineData("var section = new NetworkingSection(); section.AddNetworkPolicy(\"name\", new(), x => { });", "COHFAB103", "AddNetworkPolicy")]
    [InlineData("var d = new Example { InProcess = new() };", "COHFAB104", "InProcess")]
    [InlineData("var d = new Example(); d.Kubernetes = new();", "COHFAB104", "Kubernetes")]
    [InlineData("var d = new Tier { Kubernetes = new() };", "COHFAB104", "Kubernetes")]
    [InlineData("var d = new Tier { InProcess = new() };", "COHFAB104", "InProcess")]
    [InlineData("var d = new Portable { Kubernetes = new() };", "COHFAB104", "Kubernetes")]
    [InlineData("var d = new WorkloadDeclaration { Storage = 1 };", "COHFAB104", "Storage")]
    [InlineData("Declare(new() { Storage = 1 }); static void Declare(WorkloadDeclaration declaration) { }", "COHFAB104", "Storage")]
    [InlineData("var d = new WorkloadDeclaration { OperableSettings = [] };", "COHFAB104", "OperableSettings")]
    [InlineData("var d = new IdentityHubDeclaration { Database = new() };", "COHFAB104", "Database")]
    public async Task Analyze_InvalidSpelling_ShouldReportErrorAtSpelling(string source, string id, string offendingText)
    {
        var diagnostics = await AnalyzeAsync(source);

        diagnostics.ShouldContain(diagnostic => diagnostic.Id.StartsWith("CS", StringComparison.Ordinal)
            && diagnostic.Severity == DiagnosticSeverity.Error);
        var refusal = diagnostics.Where(diagnostic => diagnostic.Id.StartsWith("COHFAB", StringComparison.Ordinal)).ShouldHaveSingleItem();
        refusal.Id.ShouldBe(id);
        refusal.Severity.ShouldBe(DiagnosticSeverity.Error);
        refusal.Location.SourceTree!.GetText().ToString(refusal.Location.SourceSpan).ShouldBe(offendingText);
    }

    /// <summary>Checks that legal writes and unrelated C# errors receive no Fabric diagnostic.</summary>
    [Theory(DisplayName = "Cohesion Test [Fabric analyzer] - Legal Fabric syntax and unrelated C# cases should receive no Fabric error")]
    [InlineData("var d = new Example { Settings = new() { [\"k\"] = 1 }, List = [1, 2] };", true)]
    [InlineData("var d = new Example(); var n = nameof(d.Count); d.Count = 1;", true)]
    [InlineData("var d = new Example(); (d.Count, d.Count) = (1, 2);", true)]
    [InlineData("var d = new Example(); d?.Count = 1;", true)]
    [InlineData("var m = new Settings(); m[\"k\"] = 1;", true)]
    [InlineData("var hatch = new WorkloadHatch { Ignition = new() { Value = 1 } };", true)]
    [InlineData("var d = new WorkloadDeclaration { Kubernetes = new() };", true)]
    [InlineData("var b = new CustomBuilder(); b.Add(\"name\", new object());", true)]
    [InlineData("var section = new KubernetesSection(); section.Kubernetes = 1;", true)]
    [InlineData("var d = new Example { List = [.. new[] { 1, 2 }] };", true)]
    [InlineData("PodTemplatePatches patches = [];", false)]
    [InlineData("var section = new ExternalSection(); section.AddExposure(\"name\", new());", false)]
    [InlineData("var d = new ExternalSection { Kubernetes = new() };", false)]
    [InlineData("var d = new ExternalSection(); var x = d.WriteOnly;", false)]
    public async Task Analyze_OtherSpelling_ShouldLeaveFabricDiagnosticsEmpty(string source, bool valid)
    {
        var diagnostics = await AnalyzeAsync(source);

        diagnostics.ShouldNotContain(diagnostic => diagnostic.Id.StartsWith("COHFAB", StringComparison.Ordinal));
        diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBe(!valid);
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        const string imports = "using System.Collections.Generic; using Assimalign.Cohesion.Fabric; using Assimalign.Cohesion.Fabric.Providers;\n";
        var tree = CSharpSyntaxTree.ParseText(imports + source, _parseOptions, "Program.cs");
        return _compilation.AddSyntaxTrees(tree).WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new FabricAuthoringAnalyzer()))
            .GetAllDiagnosticsAsync(CancellationToken.None);
    }
}

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.SourceGeneration.Fabric;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Assimalign.Cohesion.Testing;

internal sealed class FabricConsumerCompilation
{
    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.CSharp14);
    private static readonly ImmutableArray<DiagnosticAnalyzer> _analyzers = [new FabricAuthoringAnalyzer()];
    private readonly CSharpCompilation _compilation;
    private readonly string _imports;

    internal FabricConsumerCompilation(Assembly testAssembly)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(Directory.GetFiles(AppContext.BaseDirectory, "Assimalign.Cohesion.*.dll"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        _compilation = CSharpCompilation.Create(
            "FabricConsumer",
            references: paths.Select(path => MetadataReference.CreateFromFile(path)),
            options: new(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

        _imports = "using Assimalign.Cohesion.Fabric.Providers;\n"
            + "using Assimalign.Cohesion.Fabric;\n"
            + "using Assimalign.Cohesion.Fabric.Application.Hosting;\n"
            + $"using {testAssembly.GetName().Name}.TestObjects;\n\n";
    }

    internal async Task<Diagnostic[]> ErrorsAsync(string source, CancellationToken cancellationToken)
    {
        var tree = CSharpSyntaxTree.ParseText(_imports + source, _parseOptions, path: "AppHost.cs");
        var compilation = _compilation.AddSyntaxTrees(tree).WithAnalyzers(_analyzers);
        var diagnostics = await compilation.GetAllDiagnosticsAsync(cancellationToken);
        return diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
    }
}

using System;
using System.IO;
using System.Linq;
using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Assimalign.Cohesion.Testing;

internal sealed class FabricConsumerCompilation
{
    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.CSharp14);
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
            + "using Assimalign.Cohesion.Fabric.Hosting;\n"
            + $"using {testAssembly.GetName().Name}.TestObjects;\n\n";
    }

    internal Diagnostic[] Errors(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(_imports + source, _parseOptions, path: "AppHost.cs");
        return _compilation.AddSyntaxTrees(tree).GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
    }
}

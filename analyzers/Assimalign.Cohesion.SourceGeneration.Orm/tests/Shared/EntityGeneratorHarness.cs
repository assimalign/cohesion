using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Shouldly;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.SourceGeneration.Orm.Tests;

internal static class EntityGeneratorHarness
{
    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.Preview);

    private static readonly ImmutableArray<MetadataReference> _references =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(OrmEntityAttribute).Assembly.Location)
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();

    internal static SyntaxTree Parse(string source, string path)
        => CSharpSyntaxTree.ParseText(source, _parseOptions, path);

    internal static CSharpCompilation Compile(string source, string name = "Consumer")
        => CSharpCompilation.Create(name, [Parse(source, "Entities.cs")], _references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    internal static GeneratorDriver CreateDriver()
        => CSharpGeneratorDriver.Create([new EntityGenerator().AsSourceGenerator()], parseOptions: _parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

    internal static GeneratorRun Run(string source, string? entity = null, MetadataReference? reference = null, string? secondPart = null, string name = "Consumer")
    {
        var compilation = Compile(source, name);
        if (secondPart is not null)
        {
            compilation = compilation.AddSyntaxTrees(Parse(secondPart, "Part.cs"));
        }

        if (reference is not null)
        {
            compilation = compilation.AddReferences(reference);
        }

        if (entity is not null)
        {
            string probe = $$"""
                using System.Linq;

                using Assimalign.Cohesion.Orm;

                public static class Probe
                {
                    public static (string[], string[]) Read() => Describe<global::{{entity}}>();

                    private static (string[], string[]) Describe<T>() where T : class, IOrmEntity<T>
                    {
                        var members = T.Members;
                        return (T.Navigations.ToArray(), members.Where(p => p.StoredType is not null)
                            .Select(p => p.Path + ": " + p.StoredType!.Name +
                                (p.IsRequired && !members.Any(parent => !parent.IsRequired && p.Path.StartsWith(parent.Path + ".")) ? "" : "?"))
                            .ToArray());
                    }
                }
                """;
            compilation = compilation.AddSyntaxTrees(Parse(probe, "Probe.cs"));
        }

        var driver = CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return new GeneratorRun(output, driver.GetRunResult().Results.Single());
    }

    internal static byte[] Emit(Compilation compilation, bool referenceAssembly = false)
    {
        using var stream = new MemoryStream();
        var options = new EmitOptions(metadataOnly: referenceAssembly, includePrivateMembers: !referenceAssembly);
        var result = compilation.Emit(stream, options: options);
        result.Diagnostics.ShouldBeEmpty();
        return stream.ToArray();
    }

    internal static (string[] Navigations, string[] Properties) Probe(Compilation output, byte[]? dependency = null)
        => Execute<(string[], string[])>(output, dependency);

    internal static T Execute<T>(Compilation output, byte[]? dependency = null)
    {
        var context = new AssemblyLoadContext("Consumer", isCollectible: true);
        try
        {
            if (dependency is not null)
            {
                using var reference = new MemoryStream(dependency);
                context.LoadFromStream(reference);
            }

            using var stream = new MemoryStream(Emit(output));
            var assembly = context.LoadFromStream(stream);
            var read = assembly.GetType("Probe")!.GetMethod("Read")!;
            return read.CreateDelegate<Func<T>>()();
        }
        finally
        {
            context.Unload();
        }
    }

    internal sealed record GeneratorRun(Compilation Output, GeneratorRunResult Result)
    {
        internal ImmutableArray<Diagnostic> Diagnostics => Result.Diagnostics.AddRange(Output.GetDiagnostics());

        internal (string[] Navigations, string[] Properties) Read(byte[]? dependency = null)
        {
            Diagnostics.ShouldBeEmpty();
            return Probe(Output, dependency);
        }
    }
}

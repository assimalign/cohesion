using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

namespace Assimalign.Cohesion.SourceGeneration.Fabric;

/// <summary>
/// Generates project types and callable program entries under <c>Projects</c>.
/// </summary>
/// <remarks>
/// The build hands each referenced program project over as an additional file, with the resource type the
/// project's SDK names. The generator reads that metadata only, never the file.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class ProgramProjectGenerator : IIncrementalGenerator
{
    private const string ContainerName = "Projects";
    private const string ProgramsName = "Programs";
    private const string WithImagesName = "WithImages";
    private const string ApplicationRunnerMetadataName = "Assimalign.Cohesion.Fabric.IApplicationRunner";
    private const string ProgramImagesMetadataName = "Assimalign.Cohesion.Fabric.ProgramImages";
    private const string ContractMetadataName = "Assimalign.Cohesion.Fabric.IProgramProject`1";
    private const string ResourceMetadataName = "Assimalign.Cohesion.Fabric.Resource";
    private const string MetadataPrefix = "build_metadata.AdditionalFiles.";

    private static readonly DiagnosticDescriptor _unknownResourceType = new(
        "COHFAB105",
        "Program project names an unknown resource type",
        "Project '{0}' backs the resource type '{1}', which is not a fabric resource type this project can use, so no project type was generated for it",
        "Fabric",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor _duplicateProjectType = new(
        "COHFAB106",
        "Program projects share one project type name",
        "Project '{0}' would generate the project type 'Projects.{1}', which another referenced project already generates",
        "Fabric",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var projects = context.AdditionalTextsProvider.Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (input, _) => ReadProject(input.Left.Path, input.Right.GetOptions(input.Left)))
            .Where(static project => project is not null)
            .Collect();
        var output = projects.Combine(context.CompilationProvider)
            .Select(static (input, cancellationToken) => CreateOutput(input.Right, input.Left, cancellationToken));

        context.RegisterSourceOutput(output, static (context, output) =>
        {
            foreach (var refusal in output.Refusals)
            {
                var descriptor = refusal.Duplicate ? _duplicateProjectType : _unknownResourceType;
                var location = Location.Create(refusal.File, default, default);
                context.ReportDiagnostic(Diagnostic.Create(descriptor, location, refusal.Project, refusal.Argument));
            }

            if (output.Source is { } source)
            {
                context.AddSource("Projects.g.cs", SourceText.From(source, Encoding.UTF8));
            }
        });

        var projectFile = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            options.GlobalOptions.TryGetValue("build_property.CohesionAppHostProjectFile", out string? path) ? path : null);
        var images = context.CompilationProvider
            .Select(static (compilation, _) => IsVisible(compilation, ApplicationRunnerMetadataName)
                && IsVisible(compilation, ProgramImagesMetadataName))
            .Combine(projectFile)
            .Combine(projects)
            .Select(static (input, _) => input.Left.Left ? EmitImages(input.Left.Right, input.Right) : null);

        context.RegisterSourceOutput(images, static (context, source) =>
        {
            if (source is not null)
            {
                context.AddSource("Projects.Images.g.cs", SourceText.From(source, Encoding.UTF8));
            }
        });
    }

    private static bool IsResource(INamedTypeSymbol type, INamedTypeSymbol resource)
    {
        for (var parent = type; parent is not null; parent = parent.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(parent, resource))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsVisible(Compilation compilation, string metadataName)
        => compilation.GetTypeByMetadataName(metadataName) is { } type
            && compilation.IsSymbolAccessibleWithin(type, compilation.Assembly);

    private static ProgramProject? ReadProject(string file, AnalyzerConfigOptions options)
    {
        if (!options.TryGetValue(MetadataPrefix + "CohesionProgramResourceType", out string? resourceType)
            || string.IsNullOrWhiteSpace(resourceType))
        {
            return null;
        }

        options.TryGetValue(MetadataPrefix + "CohesionProgramName", out string? name);
        options.TryGetValue(MetadataPrefix + "CohesionProgramPath", out string? path);
        options.TryGetValue(MetadataPrefix + "CohesionProgramAssemblyName", out string? assemblyName);
        return new ProgramProject(
            file,
            string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file) : name!.Trim(),
            string.IsNullOrWhiteSpace(path) ? Path.GetFileName(file) : path!.Trim(),
            string.IsNullOrWhiteSpace(assemblyName) ? null : assemblyName!.Trim(),
            resourceType!.Trim());
    }

    private static ProjectsOutput CreateOutput(Compilation compilation, ImmutableArray<ProgramProject?> projects, CancellationToken cancellationToken)
    {
        // A compilation without the contract cannot use a project type, so it gets none.
        if (projects.IsDefaultOrEmpty
            || compilation.GetTypeByMetadataName(ContractMetadataName) is not { } contract
            || compilation.GetTypeByMetadataName(ResourceMetadataName) is not { } resource)
        {
            return ProjectsOutput.Empty;
        }

        var refusals = ImmutableArray.CreateBuilder<Refusal>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var source = new StringBuilder();
        var entries = new StringBuilder();
        foreach (var project in projects.OfType<ProgramProject>()
            .OrderBy(static project => project.Name, StringComparer.Ordinal)
            .ThenBy(static project => project.File, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ResolveResource(compilation, resource, project.ResourceType) is not { } resourceType)
            {
                refusals.Add(new Refusal(project.File, project.Name, project.ResourceType, Duplicate: false));
                continue;
            }

            string identifier = GetIdentifier(project.Name);
            if (!names.Add(identifier))
            {
                refusals.Add(new Refusal(project.File, project.Name, identifier, Duplicate: true));
                continue;
            }

            AppendProject(source, contract, resourceType, project, identifier);
            if (FindBridge(compilation, project.AssemblyName) is { } bridge)
            {
                entries.Append("            [").Append(identifier).Append(".Path] = ")
                    .Append(bridge.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).AppendLine(".RunTierAsync,");
            }
        }

        return new ProjectsOutput(
            names.Count == 0 ? null : Emit(source, entries),
            new EquatableArray<Refusal>(refusals.ToImmutable()));
    }

    private static INamedTypeSymbol? ResolveResource(Compilation compilation, INamedTypeSymbol resource, string metadataName)
        => compilation.GetTypeByMetadataName(metadataName) is { IsGenericType: false, TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } type
            && compilation.IsSymbolAccessibleWithin(type, compilation.Assembly)
            && IsResource(type, resource)
                ? type
                : null;

    private static INamedTypeSymbol? FindBridge(Compilation compilation, string? assemblyName)
    {
        if (assemblyName is null)
        {
            return null;
        }

        // Use the same assembly-name transformation as ProgramBridgeGenerator, without C# keyword escapes
        // because the lookup uses metadata names.
        string[] segments = assemblyName.Split('.');
        for (int index = 0; index < segments.Length; index++)
        {
            string name = new(segments[index]
                .Select(static character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
            segments[index] = name.Length == 0 || char.IsDigit(name[0]) ? "_" + name : name;
        }
        string metadataName = "Assimalign.Cohesion.Generated." + string.Join(".", segments) + ".ProgramBridge";
        if (compilation.GetTypeByMetadataName(metadataName) is not { IsStatic: true, DeclaredAccessibility: Accessibility.Public } bridge
            || !string.Equals(bridge.ContainingAssembly.Name, assemblyName, StringComparison.Ordinal)
            || !compilation.References.Any(reference => (reference.Properties.Aliases.IsDefaultOrEmpty
                    || reference.Properties.Aliases.Contains("global"))
                && SymbolEqualityComparer.Default.Equals(compilation.GetAssemblyOrModuleSymbol(reference), bridge.ContainingAssembly)))
        {
            return null;
        }

        var integer = compilation.GetSpecialType(SpecialType.System_Int32);
        var task = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1")?.Construct(integer);
        return bridge.GetMembers("RunTierAsync").OfType<IMethodSymbol>().Any(method =>
            method is { IsStatic: true, IsAbstract: false, IsGenericMethod: false,
                DeclaredAccessibility: Accessibility.Public, RefKind: RefKind.None, Parameters.Length: 2 }
            && SymbolEqualityComparer.Default.Equals(method.ReturnType, task)
            && method.Parameters[0] is { RefKind: RefKind.None, Type.SpecialType: SpecialType.System_String }
            && method.Parameters[1] is { RefKind: RefKind.None, Type: IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_String } })
                ? bridge
                : null;
    }

    private static void AppendProject(StringBuilder source, INamedTypeSymbol contract, INamedTypeSymbol resourceType, ProgramProject project, string identifier)
    {
        string contractName = contract.Construct(resourceType).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        source.AppendLine();
        source.AppendLine("    /// <summary>");
        source.Append("    /// The project <c>").Append(EscapeXml(project.Name)).AppendLine("</c>.");
        source.AppendLine("    /// </summary>");
        source.Append("    internal sealed class ").Append(identifier).Append(" : ").AppendLine(contractName);
        source.AppendLine("    {");
        source.Append("        private ").Append(identifier).AppendLine("()");
        source.AppendLine("        {");
        source.AppendLine("        }");
        source.AppendLine();
        source.AppendLine("        /// <inheritdoc />");
        source.Append("        public static string Path => ").Append(SymbolDisplay.FormatLiteral(project.Path, quote: true)).AppendLine(";");
        if (project.AssemblyName is { } assemblyName)
        {
            source.AppendLine();
            source.AppendLine("        /// <inheritdoc />");
            source.Append("        public static string? AssemblyName => ").Append(SymbolDisplay.FormatLiteral(assemblyName, quote: true)).AppendLine(";");
        }

        source.AppendLine("    }");
    }

    private static string Emit(StringBuilder projects, StringBuilder entries)
    {
        const string entryPoint = "global::System.Func<string?, string[], global::System.Threading.Tasks.Task<int>>";
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable enable");
        source.AppendLine();
        source.AppendLine("/// <summary>");
        source.AppendLine("/// The program projects this project references, one type for each.");
        source.AppendLine("/// </summary>");
        source.Append("internal static partial class ").AppendLine(ContainerName);
        source.AppendLine("{");
        source.AppendLine("    /// <summary>");
        source.AppendLine("    /// The entry points supplied by referenced program assemblies, keyed by project path.");
        source.AppendLine("    /// </summary>");
        source.Append("    public static global::System.Collections.Generic.IReadOnlyDictionary<string, ")
            .Append(entryPoint).Append("> ").Append(ProgramsName).AppendLine(" { get; } =");
        source.Append("        new global::System.Collections.ObjectModel.ReadOnlyDictionary<string, ")
            .Append(entryPoint).AppendLine(">(");
        source.Append("        new global::System.Collections.Generic.Dictionary<string, ").Append(entryPoint)
            .AppendLine(">(global::System.StringComparer.Ordinal)");
        source.AppendLine("        {");
        source.Append(entries);
        source.AppendLine("        });");
        source.Append(projects);
        source.AppendLine("}");
        return source.ToString();
    }

    private static string EmitImages(string? projectFile, ImmutableArray<ProgramProject?> projects)
    {
        var names = new HashSet<string>(projects.OfType<ProgramProject>().Select(static project => GetIdentifier(project.Name)),
            StringComparer.Ordinal);
        string runnerName = "ProgramImageRunner";
        while (names.Contains(runnerName))
        {
            runnerName += "_";
        }

        string projectFileExpression = string.IsNullOrWhiteSpace(projectFile)
            ? "null"
            : SymbolDisplay.FormatLiteral(projectFile!, quote: true);

        return $$"""
            // <auto-generated/>
            #nullable enable

            internal static partial class Projects
            {
                /// <summary>
                /// Resolves program images before passing the model to the supplied runner.
                /// </summary>
                /// <param name="inner">The runner that receives the model with images.</param>
                /// <param name="images">The build or image map options. Defaults to building from the AppHost project.</param>
                /// <returns>A runner that applies the images before running the model.</returns>
                public static global::{{ApplicationRunnerMetadataName}} {{WithImagesName}}(
                    global::{{ApplicationRunnerMetadataName}} inner, global::{{ProgramImagesMetadataName}}? images = null)
                {
                    global::System.ArgumentNullException.ThrowIfNull(inner);
                    images ??= new global::{{ProgramImagesMetadataName}}();
                    if (images.ImagesFile is null && images.ProjectFile is null)
                    {
                        images = images with { ProjectFile = {{projectFileExpression}} };
                    }
                    return new {{runnerName}}(inner, images);
                }

                private sealed class {{runnerName}} : global::{{ApplicationRunnerMetadataName}}
                {
                    private readonly global::{{ApplicationRunnerMetadataName}} _inner;
                    private readonly global::{{ProgramImagesMetadataName}} _images;

                    internal {{runnerName}}(global::{{ApplicationRunnerMetadataName}} inner, global::{{ProgramImagesMetadataName}} images)
                    {
                        _inner = inner;
                        _images = images;
                    }

                    public async global::System.Threading.Tasks.Task RunAsync(
                        global::Assimalign.Cohesion.Fabric.ResourceModel model,
                        global::System.Threading.CancellationToken cancellationToken = default)
                    {
                        var resolved = await _images.ApplyAsync(model, cancellationToken).ConfigureAwait(false);
                        await _inner.RunAsync(resolved, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            """;
    }

    // The project's name with every character an identifier cannot hold replaced by an underscore.
    internal static string GetIdentifier(string project)
    {
        var builder = new StringBuilder(project.Length + 1);
        foreach (char character in project)
        {
            builder.Append(SyntaxFacts.IsIdentifierPartCharacter(character) ? character : '_');
        }

        if (builder.Length == 0 || !SyntaxFacts.IsIdentifierStartCharacter(builder[0]))
        {
            builder.Insert(0, '_');
        }

        string identifier = builder.ToString();

        // Reserve the enclosing type's name and its generated members.
        if (identifier is ContainerName or ProgramsName or WithImagesName)
        {
            return identifier + "_";
        }

        return SyntaxFacts.GetKeywordKind(identifier) == SyntaxKind.None ? identifier : "@" + identifier;
    }

    private static string EscapeXml(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private sealed record ProgramProject(string File, string Name, string Path, string? AssemblyName, string ResourceType);

    private sealed record Refusal(string File, string Project, string Argument, bool Duplicate);

    private sealed record ProjectsOutput(string? Source, EquatableArray<Refusal> Refusals)
    {
        internal static ProjectsOutput Empty { get; } = new(null, EquatableArray<Refusal>.Empty);
    }
}

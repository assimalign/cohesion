using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using Assimalign.Cohesion.SourceGeneration.Internal;

namespace Assimalign.Cohesion.SourceGeneration;

/// <summary>
/// Generates the callable entry point for a program's primary entry and named tiers.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ProgramBridgeGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor _invalidTier = new(
        "COHTIER0001",
        "Invalid program tier entry",
        "Tier '{0}' with entry '{1}' must have a unique, nonempty name and resolve to public static Task<int> {1}(string[] args)",
        "Program",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var entries = context.AdditionalTextsProvider.Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (input, _) => ReadEntry(input.Right.GetOptions(input.Left)))
            .Where(static entry => entry is not null)
            .Collect();
        var enabled = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            options.GlobalOptions.TryGetValue("build_property.CohesionGenerateProgramBridge", out string? value)
            && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
        var input = entries.Combine(enabled).Combine(context.CompilationProvider)
            .Select(static (input, cancellationToken) => CreateBridge(input.Right, input.Left.Left, input.Left.Right, cancellationToken));

        context.RegisterSourceOutput(input, static (context, bridge) =>
        {
            foreach (var entry in bridge.InvalidEntries)
            {
                var location = Location.Create(entry.Project, default, default);
                context.ReportDiagnostic(Diagnostic.Create(_invalidTier, location, entry.Tier, entry.Method));
            }

            if (bridge.Source is { } source)
            {
                context.AddSource("ProgramBridge.g.cs", SourceText.From(source, Encoding.UTF8));
            }
        });
    }

    private static TierEntry? ReadEntry(AnalyzerConfigOptions options)
    {
        if (!options.TryGetValue("build_metadata.AdditionalFiles.CohesionTierProject", out string? project)
            || project is not { Length: > 0 })
        {
            return null;
        }

        options.TryGetValue("build_metadata.AdditionalFiles.CohesionTierName", out string? name);
        options.TryGetValue("build_metadata.AdditionalFiles.Entry", out string? method);
        return new TierEntry(name ?? string.Empty, method ?? string.Empty, project);
    }

    private static BridgeOutput CreateBridge(Compilation compilation, ImmutableArray<TierEntry?> entries, bool enabled, CancellationToken cancellationToken)
    {
        if (!enabled && entries.IsEmpty)
        {
            return new BridgeOutput(null, EquatableArray<TierEntry>.Empty);
        }

        var invalid = ImmutableArray.CreateBuilder<TierEntry>();
        var tiers = new Dictionary<string, string>(StringComparer.Ordinal);
        var taskOfInt = compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1")
            ?.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        foreach (var entry in entries.OfType<TierEntry>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Tier) || tiers.ContainsKey(entry.Tier)
                || ResolveTier(compilation, entry.Method, taskOfInt) is not { } method)
            {
                invalid.Add(entry);
                continue;
            }

            tiers.Add(entry.Tier, QualifiedMethod(method));
        }

        var primary = compilation.GetEntryPoint(cancellationToken);
        string? source = primary is null ? null : Emit(compilation, primary, taskOfInt, tiers);
        return new BridgeOutput(source, new EquatableArray<TierEntry>(invalid.ToImmutable()));
    }

    private static IMethodSymbol? ResolveTier(Compilation compilation, string entry, INamedTypeSymbol? taskOfInt)
    {
        int separator = entry.LastIndexOf('.');
        if (separator <= 0 || separator == entry.Length - 1 || taskOfInt is null)
        {
            return null;
        }

        string typeName = entry.Substring(0, separator);
        string methodName = entry.Substring(separator + 1);
        IMethodSymbol? match = null;
        // Entry metadata uses C#-style dots for nested types. Roslyn metadata names use '+'.
        for (int boundary = typeName.Length; ; )
        {
            foreach (var type in compilation.GetTypesByMetadataName(typeName))
            {
                foreach (var method in type.GetMembers(methodName).OfType<IMethodSymbol>())
                {
                    if (method is not
                        {
                            MethodKind: MethodKind.Ordinary, DeclaredAccessibility: Accessibility.Public,
                            IsStatic: true, IsGenericMethod: false, IsAbstract: false, IsVararg: false, RefKind: RefKind.None,
                            Parameters.Length: 1, ReturnNullableAnnotation: not NullableAnnotation.Annotated,
                        }
                        || method.Parameters[0] is not { RefKind: RefKind.None, Type: IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_String } }
                        || !SymbolEqualityComparer.Default.Equals(method.ReturnType, taskOfInt)
                        || !CanCallDirectly(compilation, method))
                    {
                        continue;
                    }

                    if (match is not null)
                    {
                        return null;
                    }

                    match = method;
                }
            }

            boundary = boundary > 0 ? typeName.LastIndexOf('.', boundary - 1) : -1;
            if (boundary < 0)
            {
                return match;
            }

            typeName = typeName.Substring(0, boundary) + "+" + typeName.Substring(boundary + 1);
        }
    }

    private static bool CanCallDirectly(Compilation compilation, IMethodSymbol method)
    {
        for (var type = method.ContainingType; type is not null; type = type.ContainingType)
        {
            if (type.IsFileLocal || type.Arity != 0)
            {
                return false;
            }
        }

        return method.CanBeReferencedByName && compilation.IsSymbolAccessibleWithin(method, compilation.Assembly);
    }

    private static string QualifiedMethod(IMethodSymbol method)
        => method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ".@" + method.Name;

    private static string Emit(Compilation compilation, IMethodSymbol primary, INamedTypeSymbol? taskOfInt, Dictionary<string, string> tiers)
    {
        const string task = "global::System.Threading.Tasks.Task";
        const string taskResult = task + "<int>";
        string assembly = compilation.AssemblyName ?? "Program";
        bool direct = CanCallDirectly(compilation, primary);
        bool hasArgs = primary.Parameters.Length != 0;
        string callArgs = direct ? hasArgs ? "args" : "" : hasArgs ? "default, args" : "default";
        string call = (direct ? QualifiedMethod(primary) : "CallMain") + "(" + callArgs + ")";
        string returnType = primary.ReturnsVoid ? "void"
            : primary.ReturnType.SpecialType == SpecialType.System_Int32 ? "int"
            : SymbolEqualityComparer.Default.Equals(primary.ReturnType, taskOfInt) ? taskResult
            : task;
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable enable");
        source.Append("namespace ").Append(GetBridgeNamespace(assembly)).AppendLine(";");
        source.AppendLine();
        source.AppendLine("/// <summary>Calls the program's entry points in the current process.</summary>");
        source.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        source.AppendLine("public static class ProgramBridge");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>Runs a named tier, or the primary entry when the tier is null or empty.</summary>");
        source.Append("    public static ").Append(taskResult).AppendLine(" RunTierAsync(string? tier, string[] args) => tier switch");
        source.AppendLine("    {");
        source.AppendLine("        null or \"\" => RunPrimaryAsync(args),");
        foreach (var tier in tiers.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            source.Append("        ").Append(SymbolDisplay.FormatLiteral(tier.Key, quote: true))
                .Append(" => ").Append(tier.Value).AppendLine("(args),");
        }

        source.AppendLine("        _ => throw new global::System.ArgumentException(\"The program does not declare this tier.\", nameof(tier)),");
        source.AppendLine("    };");
        source.AppendLine();
        source.Append("    private static ");
        if (returnType == task)
        {
            source.Append("async ");
        }

        source.Append(taskResult).AppendLine(" RunPrimaryAsync(string[] args)");
        source.AppendLine("    {");
        switch (returnType)
        {
            case "void":
                source.Append("        ").Append(call).AppendLine(";");
                source.Append("        return ").Append(task).AppendLine(".FromResult(0);");
                break;
            case "int":
                source.Append("        return ").Append(task).Append(".FromResult(").Append(call).AppendLine(");");
                break;
            case taskResult:
                source.Append("        return ").Append(call).AppendLine(";");
                break;
            default:
                source.Append("        await ").Append(call).AppendLine(".ConfigureAwait(false);");
                source.AppendLine("        return 0;");
                break;
        }

        source.AppendLine("    }");
        if (!direct)
        {
            AppendAccessor(source, compilation, primary, returnType, assembly, hasArgs);
        }

        source.AppendLine("}");
        return source.ToString();
    }

    private static void AppendAccessor(StringBuilder source, Compilation compilation, IMethodSymbol primary, string returnType, string assembly, bool hasArgs)
    {
        var containingType = primary.ContainingType;
        string target = !containingType.IsStatic && !containingType.IsFileLocal && compilation.IsSymbolAccessibleWithin(containingType, compilation.Assembly)
            ? containingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + (containingType.IsReferenceType ? "?" : "")
            : "[global::System.Runtime.CompilerServices.UnsafeAccessorType("
                + SymbolDisplay.FormatLiteral(GetRuntimeTypeName(containingType, assembly), quote: true) + ")] object?";

        source.AppendLine();
        source.Append("    [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.StaticMethod, Name = ")
            .Append(SymbolDisplay.FormatLiteral(primary.MetadataName, quote: true)).AppendLine(")]");
        source.Append("    private static extern ").Append(returnType).Append(" CallMain(").Append(target)
            .Append(" program").Append(hasArgs ? ", string[] args" : "").AppendLine(");");
    }

    private static string GetRuntimeTypeName(INamedTypeSymbol type, string assembly)
    {
        var types = new Stack<string>();
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            types.Push(current.MetadataName);
        }

        var namespaces = new Stack<string>();
        for (var ns = type.ContainingNamespace; !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
        {
            namespaces.Push(ns.MetadataName);
        }

        string qualified = namespaces.Count == 0 ? string.Join("+", types) : string.Join(".", namespaces) + "." + string.Join("+", types);
        return qualified + ", " + assembly;
    }

    internal static string GetBridgeNamespace(string assembly)
        => "Assimalign.Cohesion.Generated." + string.Join(".", assembly.Split('.').Select(static segment =>
        {
            string identifier = new(segment.Select(static character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
            if (identifier.Length == 0 || char.IsDigit(identifier[0]))
            {
                identifier = "_" + identifier;
            }

            return SyntaxFacts.GetKeywordKind(identifier) == SyntaxKind.None ? identifier : "@" + identifier;
        }));

    private sealed record TierEntry(string Tier, string Method, string Project);

    private sealed record BridgeOutput(string? Source, EquatableArray<TierEntry> InvalidEntries);
}

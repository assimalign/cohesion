using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

using Assimalign.Cohesion.SourceGeneration.Orm.Internal;

namespace Assimalign.Cohesion.SourceGeneration.Orm;

/// <summary>
/// Generates entity descriptions for marked classes and complete entities for listed models.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EntityGenerator : IIncrementalGenerator
{
    /// <summary>
    /// Registers the incremental reader, source writer and diagnostic reporter for entity declarations.
    /// </summary>
    /// <param name="context">The generator initialization context supplied by the compiler.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var marks = context.SyntaxProvider.ForAttributeWithMetadataName(
            EntityReader.AttributeName,
            static (node, _) => node.Kind() is SyntaxKind.ClassDeclaration or SyntaxKind.RecordDeclaration or SyntaxKind.CompilationUnit,
            static (context, _) => context.TargetNode).Collect();
        var root = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            options.GlobalOptions.TryGetValue("build_property.RootNamespace", out string? value) ? value : null);

        // A new model can turn a value into a relationship in any of the other declarations.
        var result = marks.Combine(context.CompilationProvider).Combine(root)
            .Select(static (input, token) => ModelReader.Read(input.Left.Left, input.Left.Right, input.Right, token));
        var entities = result.SelectMany(static (run, _) => run.Sources).WithTrackingName("Entity");
        context.RegisterSourceOutput(entities, static (context, source) =>
            context.AddSource(source.Hint, SourceText.From(source.Text, Encoding.UTF8)));

        var diagnostics = result.SelectMany(static (run, _) => run.Diagnostics);
        context.RegisterSourceOutput(diagnostics, static (context, info) =>
            context.ReportDiagnostic(Diagnostic.Create(info.Descriptor, info.Location, info.Arguments.ToArray())));
    }
}

using System.Collections.Immutable;

using Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Assimalign.Cohesion.SourceGeneration.Fabric;

/// <summary>Explains unsupported Fabric AppHost declaration syntax alongside the compiler errors.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class FabricAuthoringAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor _writeOnly = CreateRule("COHFAB101", "Write-only declaration member");
    private static readonly DiagnosticDescriptor _collection = CreateRule("COHFAB102", "Incorrect declaration collection syntax");
    private static readonly DiagnosticDescriptor _wrongSection = CreateRule("COHFAB103", "Incorrect declaration section");
    private static readonly DiagnosticDescriptor _wrongMember = CreateRule("COHFAB104", "Unsupported declaration member");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }
        = ImmutableArray.Create(_writeOnly, _collection, _wrongSection, _wrongMember);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterSyntaxNodeAction(AnalyzeMember,
            SyntaxKind.SimpleMemberAccessExpression, SyntaxKind.MemberBindingExpression, SyntaxKind.IdentifierName);
        context.RegisterSyntaxNodeAction(AnalyzeElement,
            SyntaxKind.ElementAccessExpression, SyntaxKind.ElementBindingExpression);
        context.RegisterSyntaxNodeAction(AnalyzeAssignment, SyntaxKind.SimpleAssignmentExpression);
        context.RegisterSyntaxNodeAction(AnalyzeCollectionSyntax,
            SyntaxKind.ObjectCreationExpression, SyntaxKind.ImplicitObjectCreationExpression, SyntaxKind.CollectionExpression);
        context.RegisterSyntaxNodeAction(AnalyzeCollectionCopy,
            SyntaxKind.SimpleAssignmentExpression, SyntaxKind.EqualsValueClause, SyntaxKind.Argument,
            SyntaxKind.ReturnStatement, SyntaxKind.ArrowExpressionClause, SyntaxKind.CastExpression,
            SyntaxKind.SimpleLambdaExpression, SyntaxKind.ParenthesizedLambdaExpression,
            SyntaxKind.CoalesceAssignmentExpression);
    }

    private static DiagnosticDescriptor CreateRule(string id, string title)
        => new(id, title, "{0}", "Fabric", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static void AnalyzeMember(SyntaxNodeAnalysisContext context)
    {
        var site = AuthoringSyntax.GetMemberSite(context.Node);
        if (site.Name is null)
        {
            return;
        }

        var binding = context.SemanticModel.GetSymbolInfo(context.Node, context.CancellationToken);
        var receiver = AuthoringSyntax.GetType(context, site.Receiver);
        var property = AuthoringSyntax.GetProperty(binding);

        if (property is { GetMethod: null, SetMethod: not null }
            && FabricTypes.IsAuthoringType(receiver ?? property.ContainingType)
            && AuthoringSyntax.ReadsValue(context))
        {
            Report(context, _writeOnly, site.Name.GetLocation(), GetReadMessage(property.Type));
        }

        if (binding.Symbol is null && receiver is not null)
        {
            var message = DeclarationSections.GetRefusal(context, site.Name, receiver);
            if (message is not null)
            {
                Report(context, _wrongSection, site.Name.GetLocation(), message);
            }
        }
    }

    private static void AnalyzeElement(SyntaxNodeAnalysisContext context)
    {
        var receiver = AuthoringSyntax.GetElementReceiver(context.Node);
        if (FabricTypes.IsMapOrDerived(AuthoringSyntax.GetType(context, receiver))
            && AuthoringSyntax.ReadsValue(context)
            && AuthoringSyntax.GetProperty(context, context.Node) is { GetMethod: null, SetMethod: not null })
        {
            Report(context, _writeOnly, AuthoringSyntax.GetIndexerLocation(context.Node), RefusalMessages.ReadEntry);
        }
    }

    private static void AnalyzeAssignment(SyntaxNodeAnalysisContext context)
    {
        var assignment = (AssignmentExpressionSyntax)context.Node;
        var site = AuthoringSyntax.GetAssignmentSite(assignment);
        if (site.Receiver is null)
        {
            return;
        }

        var receiver = AuthoringSyntax.GetType(context, site.Receiver);
        var binding = context.SemanticModel.GetSymbolInfo(assignment.Left, context.CancellationToken);
        var property = AuthoringSyntax.GetProperty(binding);

        if (assignment.Right.IsKind(SyntaxKind.ObjectInitializerExpression)
            || assignment.Right.IsKind(SyntaxKind.CollectionInitializerExpression))
        {
            if (property is { GetMethod: null, SetMethod: not null })
            {
                if (site.Name is not null && FabricTypes.IsAuthoringType(receiver))
                {
                    Report(context, _writeOnly, site.Name.GetLocation(), GetReadMessage(property.Type));
                }
                else if (property.IsIndexer && FabricTypes.IsMapOrDerived(receiver))
                {
                    Report(context, _writeOnly, AuthoringSyntax.GetIndexerLocation(assignment.Left), RefusalMessages.ReadEntry);
                }
            }
        }

        if (site.Name is not null && FabricTypes.IsDeclaration(receiver))
        {
            var message = DeclarationMembers.GetRefusal(receiver, site.Name.Identifier.ValueText);
            // Roslyn may expose a same-named extension property even when its receiver is inapplicable.
            if (message is not null && (binding.Symbol is null || AuthoringSyntax.GetType(context, assignment.Left) is IErrorTypeSymbol))
            {
                Report(context, _wrongMember, site.Name.GetLocation(), message);
            }
        }
    }

    private static void AnalyzeCollectionSyntax(SyntaxNodeAnalysisContext context)
    {
        var expression = (ExpressionSyntax)context.Node;
        var message = DeclarationCollections.GetSyntaxRefusal(context, expression);
        if (message is not null)
        {
            Report(context, _collection, AuthoringSyntax.GetValueLocation(expression), message);
        }
    }

    private static void AnalyzeCollectionCopy(SyntaxNodeAnalysisContext context)
    {
        var expression = DeclarationCollections.GetInvalidCopy(context);
        if (expression is not null)
        {
            Report(context, _collection, AuthoringSyntax.GetValueLocation(expression), RefusalMessages.CopyCollection);
        }
    }

    private static string GetReadMessage(ITypeSymbol type)
    {
        if (FabricTypes.IsMapOrDerived(type))
        {
            return RefusalMessages.ReadMap;
        }

        return FabricTypes.IsDeclarationList(type) ? RefusalMessages.ReadList : RefusalMessages.ReadBlock;
    }

    private static void Report(SyntaxNodeAnalysisContext context, DiagnosticDescriptor rule, Location location, string message)
        => context.ReportDiagnostic(Diagnostic.Create(rule, location, message));
}

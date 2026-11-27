using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

internal static class AuthoringSyntax
{
    internal static (SimpleNameSyntax? Name, ExpressionSyntax? Receiver) GetMemberSite(SyntaxNode node)
        => node switch
        {
            MemberAccessExpressionSyntax member => (member.Name, member.Expression),
            MemberBindingExpressionSyntax member => (member.Name, GetConditionalReceiver(member)),
            IdentifierNameSyntax identifier when IsUnqualified(identifier) => (identifier, null),
            _ => default
        };

    internal static (SimpleNameSyntax? Name, ExpressionSyntax? Receiver) GetAssignmentSite(AssignmentExpressionSyntax assignment)
        => assignment.Left switch
        {
            MemberAccessExpressionSyntax member => (member.Name, member.Expression),
            IdentifierNameSyntax name when assignment.Parent is InitializerExpressionSyntax initializer
                => (name, GetInitializerReceiver(initializer)),
            ImplicitElementAccessSyntax when assignment.Parent is InitializerExpressionSyntax initializer
                => (null, GetInitializerReceiver(initializer)),
            _ => default
        };

    internal static ExpressionSyntax? GetElementReceiver(SyntaxNode node)
        => node switch
        {
            ElementAccessExpressionSyntax element => element.Expression,
            ElementBindingExpressionSyntax element => GetConditionalReceiver(element),
            _ => null
        };

    internal static Location GetIndexerLocation(SyntaxNode node)
        => node switch
        {
            ElementAccessExpressionSyntax element => element.ArgumentList.GetLocation(),
            ElementBindingExpressionSyntax element => element.ArgumentList.GetLocation(),
            _ => node.GetLocation()
        };

    internal static ITypeSymbol? GetType(SyntaxNodeAnalysisContext context, ExpressionSyntax? expression)
        => expression is null ? null : context.SemanticModel.GetTypeInfo(expression, context.CancellationToken).Type;

    internal static IPropertySymbol? GetProperty(SyntaxNodeAnalysisContext context, SyntaxNode node)
        => GetProperty(context.SemanticModel.GetSymbolInfo(node, context.CancellationToken));

    internal static IPropertySymbol? GetProperty(SymbolInfo binding)
        => binding.Symbol as IPropertySymbol
            ?? (binding.CandidateSymbols.Length == 1 ? binding.CandidateSymbols[0] as IPropertySymbol : null);

    internal static ExpressionSyntax SkipParentheses(ExpressionSyntax expression)
    {
        while (expression.Parent is ParenthesizedExpressionSyntax parent)
        {
            expression = parent;
        }

        return expression;
    }

    internal static Location GetValueLocation(ExpressionSyntax expression)
    {
        var outer = SkipParentheses(expression);
        if (outer.Parent is AssignmentExpressionSyntax assignment && assignment.Right == outer)
        {
            return assignment.Left switch
            {
                MemberAccessExpressionSyntax member => member.Name.GetLocation(),
                IdentifierNameSyntax member when assignment.Parent is InitializerExpressionSyntax => member.GetLocation(),
                ImplicitElementAccessSyntax element => element.GetLocation(),
                ElementAccessExpressionSyntax element => element.ArgumentList.GetLocation(),
                _ => expression.GetLocation()
            };
        }

        return expression.GetLocation();
    }

    internal static bool ReadsValue(SyntaxNodeAnalysisContext context)
    {
        var node = context.Node;
        // Assignment to the member itself is a write. Assignment through it still takes its value.
        while (node.Parent is ParenthesizedExpressionSyntax or TupleExpressionSyntax
            || node.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax }
            || node.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == node)
        {
            node = node.Parent;
        }

        if (node.Parent is AssignmentExpressionSyntax assignment
            && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Left == node)
        {
            return false;
        }

        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor is InvocationExpressionSyntax { Expression: IdentifierNameSyntax name } invocation
                && name.Identifier.Text == "nameof"
                && context.SemanticModel.GetOperation(invocation, context.CancellationToken) is INameOfOperation)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUnqualified(IdentifierNameSyntax identifier)
        => identifier.Parent switch
        {
            MemberAccessExpressionSyntax member => member.Name != identifier,
            MemberBindingExpressionSyntax or QualifiedNameSyntax or NameColonSyntax => false,
            _ => true
        };

    private static ExpressionSyntax? GetConditionalReceiver(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor is ConditionalAccessExpressionSyntax conditional)
            {
                return conditional.Expression;
            }
        }

        return null;
    }

    private static ExpressionSyntax? GetInitializerReceiver(InitializerExpressionSyntax initializer)
        => initializer.Parent switch
        {
            BaseObjectCreationExpressionSyntax creation => creation,
            WithExpressionSyntax with => with.Expression,
            AssignmentExpressionSyntax assignment => assignment.Left,
            _ => null
        };
}

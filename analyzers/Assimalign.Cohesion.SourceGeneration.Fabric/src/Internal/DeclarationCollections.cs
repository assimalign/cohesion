using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

internal static class DeclarationCollections
{
    internal static string? GetSyntaxRefusal(SyntaxNodeAnalysisContext context, ExpressionSyntax expression)
        => expression switch
        {
            ObjectCreationExpressionSyntax creation when FabricTypes.IsDeclarationList(AuthoringSyntax.GetType(context, creation.Type))
                && !BindsConstructor(context, creation)
                => RefusalMessages.ConstructList,
            ImplicitObjectCreationExpressionSyntax when FabricTypes.IsDeclarationList(GetTargetType(context, expression))
                && !BindsConstructor(context, expression)
                => RefusalMessages.ConstructList,
            CollectionExpressionSyntax when FabricTypes.IsDeclarationMap(GetTargetType(context, expression))
                => RefusalMessages.ConstructMap,
            _ => null
        };

    private static bool BindsConstructor(SyntaxNodeAnalysisContext context, ExpressionSyntax expression)
        => context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol is IMethodSymbol;

    internal static ExpressionSyntax? GetInvalidCopy(SyntaxNodeAnalysisContext context)
    {
        var expression = context.Node switch
        {
            AssignmentExpressionSyntax assignment => assignment.Right,
            EqualsValueClauseSyntax equals => equals.Value,
            ArgumentSyntax argument when argument.Parent is BaseArgumentListSyntax => argument.Expression,
            ReturnStatementSyntax @return => @return.Expression,
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            CastExpressionSyntax cast => cast.Expression,
            LambdaExpressionSyntax lambda => lambda.ExpressionBody,
            _ => null
        };

        if (expression is null || expression is InitializerExpressionSyntax)
        {
            return null;
        }

        var info = context.SemanticModel.GetTypeInfo(expression, context.CancellationToken);
        if (info.Type is not IArrayTypeSymbol { IsSZArray: true }
            && !FabricTypes.Is(info.Type, "List`1", "System.Collections.Generic"))
        {
            return null;
        }

        return FabricTypes.IsDeclarationList(GetTargetType(context, expression)) ? expression : null;
    }

    private static ITypeSymbol? GetTargetType(SyntaxNodeAnalysisContext context, ExpressionSyntax expression)
    {
        var outer = AuthoringSyntax.SkipParentheses(expression);
        var converted = context.SemanticModel.GetTypeInfo(outer, context.CancellationToken).ConvertedType;
        if (FabricTypes.IsDeclarationList(converted) || FabricTypes.IsDeclarationMap(converted))
        {
            return converted;
        }

        // With a bad conversion, Roslyn can expose only the source type or an error type.
        // Recover the destination from the surrounding syntax when it has a single target.
        return outer.Parent switch
        {
            AssignmentExpressionSyntax assignment when assignment.Right == outer
                => AuthoringSyntax.GetType(context, assignment.Left) ?? AuthoringSyntax.GetProperty(context, assignment.Left)?.Type,
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax variable } }
                => AuthoringSyntax.GetType(context, variable.Type),
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property }
                => AuthoringSyntax.GetType(context, property.Type),
            CastExpressionSyntax cast => AuthoringSyntax.GetType(context, cast.Type),
            ArgumentSyntax { Parent: BaseArgumentListSyntax list } argument => GetArgumentTarget(context, list, argument),
            ReturnStatementSyntax or ArrowExpressionClauseSyntax
                => (context.SemanticModel.GetEnclosingSymbol(outer.SpanStart, context.CancellationToken) as IMethodSymbol)?.ReturnType,
            _ => converted
        };
    }

    private static ITypeSymbol? GetArgumentTarget(SyntaxNodeAnalysisContext context, BaseArgumentListSyntax list, ArgumentSyntax argument)
    {
        var binding = context.SemanticModel.GetSymbolInfo(list.Parent!, context.CancellationToken);
        var index = list.Arguments.IndexOf(argument);
        var name = argument.NameColon?.Name.Identifier.ValueText;
        if (binding.Symbol is IMethodSymbol method)
        {
            return GetParameterType(method, index, name);
        }

        ITypeSymbol? target = null;
        foreach (var candidate in binding.CandidateSymbols)
        {
            if (candidate is not IMethodSymbol candidateMethod || GetParameterType(candidateMethod, index, name) is not { } parameter)
            {
                return null;
            }

            if (target is not null && !SymbolEqualityComparer.Default.Equals(target, parameter))
            {
                return null;
            }

            target = parameter;
        }

        return target;
    }

    private static ITypeSymbol? GetParameterType(IMethodSymbol method, int index, string? name)
    {
        if (name is null)
        {
            return index < method.Parameters.Length ? method.Parameters[index].Type : null;
        }

        foreach (var parameter in method.Parameters)
        {
            if (parameter.Name == name)
            {
                return parameter.Type;
            }
        }

        return null;
    }
}

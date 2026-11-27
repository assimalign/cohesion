using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

internal static class DeclarationSections
{
    internal static string? GetRefusal(SyntaxNodeAnalysisContext context, SimpleNameSyntax name, ITypeSymbol receiver)
    {
        var memberName = name.Identifier.ValueText;
        if (FabricTypes.IsOrDerivesFrom(receiver, "FabricApplicationTargetSection")
            && IsPlatformSection(context.Compilation, memberName))
        {
            return memberName switch
            {
                "InProcess" => RefusalMessages.NestedInProcess,
                "Kubernetes" => RefusalMessages.NestedKubernetes,
                _ => RefusalMessages.NestedPlatform
            };
        }

        if (memberName is not ("Add" or "AddExposure" or "AddNetworkPolicy")
            || name is not IdentifierNameSyntax
            || name.Parent?.Parent is not InvocationExpressionSyntax invocation
            || invocation.Expression != name.Parent
            || context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is IMethodSymbol)
        {
            return null;
        }

        var arguments = invocation.ArgumentList.Arguments;
        var builder = FabricTypes.IsBuilder(receiver);
        if (memberName == "Add" && builder && arguments.Count == 2)
        {
            var nameArgument = arguments[0].NameColon?.Name.Identifier.ValueText == "declaration" ? arguments[1] : arguments[0];
            var stringType = context.Compilation.GetSpecialType(SpecialType.System_String);
            if (context.SemanticModel.ClassifyConversion(nameArgument.Expression, stringType).IsImplicit)
            {
                return RefusalMessages.BuilderAdd;
            }
        }

        if (memberName == "AddExposure" && FabricTypes.Is(receiver, "KubernetesSection", FabricTypes.Providers))
        {
            return RefusalMessages.KubernetesExposure;
        }

        if (memberName == "AddNetworkPolicy")
        {
            if (builder)
            {
                return arguments.Count >= 3 ? RefusalMessages.BuilderNetworkPolicyCallback : RefusalMessages.BuilderNetworkPolicy;
            }

            if (FabricTypes.Is(receiver, "NetworkingSection", FabricTypes.Providers))
            {
                return arguments.Count >= 3 ? RefusalMessages.NetworkingNetworkPolicyCallback : RefusalMessages.NetworkingNetworkPolicy;
            }
        }

        return null;
    }

    private static bool IsPlatformSection(Compilation compilation, string name)
        => name is "InProcess" or "Kubernetes" or "Docker"
            || FabricTypes.IsOrDerivesFrom(
                compilation.GetTypeByMetadataName(FabricTypes.Providers + "." + name + "Section"),
                "FabricApplicationTargetSection");
}

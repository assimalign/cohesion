using Microsoft.CodeAnalysis;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

internal static class FabricTypes
{
    internal const string Fabric = "Assimalign.Cohesion.Fabric";
    internal const string Providers = Fabric + ".Providers";

    internal static bool Is(ITypeSymbol? type, string name, string @namespace = Fabric)
        => type is INamedTypeSymbol { TypeKind: not TypeKind.Error, ContainingType: null } named
            && named.MetadataName == name && named.ContainingNamespace.ToDisplayString() == @namespace;

    internal static bool IsOrDerivesFrom(ITypeSymbol? type, string name, string @namespace = Fabric)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (Is(current, name, @namespace))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool Implements(ITypeSymbol? type, string name)
    {
        if (Is(type, name))
        {
            return true;
        }

        if (type is not null)
        {
            foreach (var implemented in type.AllInterfaces)
            {
                if (Is(implemented, name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsDeclaration(ITypeSymbol? type)
        => IsOrDerivesFrom(type, "Declaration") || IsOrDerivesFrom(type, "TierDeclaration");

    internal static bool IsAuthoringType(ITypeSymbol? type)
        => IsDeclaration(type) || Implements(type, "IPlatformOptions");

    internal static bool IsBuilder(ITypeSymbol? type)
        => Is(type, "FabricApplicationBuilder", Fabric + ".Hosting") || Implements(type, "IFabricApplicationBuilder");

    internal static bool IsDeclarationList(ITypeSymbol? type) => Is(type, "DeclarationList`1");

    internal static bool IsDeclarationMap(ITypeSymbol? type) => Is(type, "DeclarationMap`1") || Is(type, "Settings");

    internal static bool IsMapOrDerived(ITypeSymbol? type) => IsOrDerivesFrom(type, "DeclarationMap`1");
}

using Microsoft.CodeAnalysis;

namespace Assimalign.Cohesion.SourceGeneration.Fabric.Internal;

internal static class DeclarationMembers
{
    internal static string? GetRefusal(ITypeSymbol? receiver, string name)
    {
        if (name is "InProcess" or "Kubernetes")
        {
            if (FabricTypes.IsOrDerivesFrom(receiver, "ProgramDeclaration"))
            {
                return name == "InProcess" ? RefusalMessages.ProgramInProcess : RefusalMessages.ProgramKubernetes;
            }

            if (FabricTypes.IsOrDerivesFrom(receiver, "TierDeclaration"))
            {
                return name == "InProcess" ? RefusalMessages.TierInProcess : RefusalMessages.TierKubernetes;
            }

            if (name == "Kubernetes" && !SupportsKubernetesBlock(receiver))
            {
                return RefusalMessages.UnsupportedKubernetes;
            }
        }

        if (name is "Storage" or "OperableSettings" && FabricTypes.Is(receiver, "WorkloadDeclaration", FabricTypes.Providers))
        {
            return name == "Storage" ? RefusalMessages.WorkloadStorage : RefusalMessages.WorkloadOperableSettings;
        }

        return name == "Database" && FabricTypes.Is(receiver, "IdentityHubDeclaration", FabricTypes.Providers)
            ? RefusalMessages.IdentityHubDatabase
            : null;
    }

    // These portable declarations and hatches have Kubernetes blocks when the platform is in scope.
    private static bool SupportsKubernetesBlock(ITypeSymbol? receiver)
        => FabricTypes.IsOrDerivesFrom(receiver, "ProgramHatch")
            || FabricTypes.Is(receiver, "TierHatch")
            || FabricTypes.Is(receiver, "WorkloadDeclaration", FabricTypes.Providers)
            || FabricTypes.Is(receiver, "GatewayDeclaration", FabricTypes.Providers)
            || FabricTypes.Is(receiver, "ExposureDeclaration", FabricTypes.Providers)
            || FabricTypes.Is(receiver, "VolumeDeclaration", FabricTypes.Providers);
}

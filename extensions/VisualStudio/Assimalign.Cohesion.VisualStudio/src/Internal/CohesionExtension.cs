using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Commands;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[VisualStudioContribution]
internal sealed class CohesionExtension : Extension
{
    public override ExtensionConfiguration ExtensionConfiguration => new()
    {
        Metadata = new(
            "Assimalign.Cohesion.87acd82d-ea1e-4bcb-974d-afd93eb65103",
            ExtensionAssemblyVersion,
            "Assimalign",
            "Cohesion",
            "Browse Cohesion tools and run queries against a selected resource.")
        {
            Preview = true,
            InstallationTargetVersion = "[18.11,19.0)",
#if COHESION_HOST_ARM64_ONLY
            InstallationTargetArchitecture = VisualStudioArchitecture.Arm64
#elif COHESION_HOST_X64_ONLY
            InstallationTargetArchitecture = VisualStudioArchitecture.Amd64
#else
            InstallationTargetArchitecture = VisualStudioArchitecture.Amd64 | VisualStudioArchitecture.Arm64
#endif
        }
    };

    [VisualStudioContribution]
    internal static ToolbarConfiguration Toolbar => new("%Cohesion.Toolbar%")
    {
        Children = [ToolbarChild.Command<RunQueryCommand>()]
    };

    protected override void InitializeServices(IServiceCollection serviceCollection)
    {
        base.InitializeServices(serviceCollection);
        // Deviates from the repo Microsoft.Extensions.* rule per design decision: VS owns this service collection.
        serviceCollection.AddSingleton(provider =>
            new ShellSession(provider.GetRequiredService<VisualStudioExtensibility>(), ShutdownToken));
    }
}

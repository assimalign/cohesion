using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.InProcess;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares resources scoped to the in-process platform.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class InProcessSection : FabricApplicationTargetSection
{
    internal InProcessSection(IFabricApplicationBuilder app)
        : base(app, InProcessPlatform.AuthoringPlatform, runsPrivileged: false)
    {
    }
}

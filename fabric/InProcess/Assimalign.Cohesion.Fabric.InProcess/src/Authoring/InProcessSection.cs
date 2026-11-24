using Assimalign.Cohesion.Fabric.InProcess;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares resources scoped to the in-process platform.
/// </summary>
public sealed class InProcessSection : PlatformSection
{
    internal InProcessSection(CohesionApplicationBuilder app)
        : base(app, InProcessPlatform.AuthoringPlatform, runsPrivileged: false)
    {
    }
}

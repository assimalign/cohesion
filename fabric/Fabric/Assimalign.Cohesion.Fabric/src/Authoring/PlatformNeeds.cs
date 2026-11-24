using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Describes the privileges a resource requires from its platform.
/// </summary>
/// <param name="HostNetwork">Whether the resource needs host networking.</param>
/// <param name="Capabilities">The additional capabilities required by the resource.</param>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record PlatformNeeds(bool HostNetwork, params string[] Capabilities)
{
    /// <inheritdoc />
public override string ToString()
        => (HostNetwork ? "the host's network" : "extra capabilities")
            + (Capabilities.Length == 0 ? "" : " and " + string.Join(", ", Capabilities));
}

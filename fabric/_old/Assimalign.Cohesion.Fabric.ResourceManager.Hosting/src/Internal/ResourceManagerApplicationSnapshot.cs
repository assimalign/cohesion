using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// One application's stored state: its revision, its resources in apply order, and the outputs they recorded.
/// </summary>
internal sealed record ResourceManagerApplicationSnapshot(
    long Revision,
    IReadOnlyList<DeployedResource> Resources,
    IReadOnlyDictionary<ResourceOutputReference, string> Outputs);

using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Store;

/// <summary>
/// A committed deployment with a complete UTF-8 Core manifest and its resources in apply order.
/// </summary>
/// <param name="Scope">The deployment key.</param>
/// <param name="Revision">The manager-assigned revision.</param>
/// <param name="Manifest">The model document, including definitions and scope.</param>
/// <param name="Resources">The applied resources, including owned plan children.</param>
/// <param name="Outputs">Ready outputs published by this scope.</param>
public sealed record ResourceManagerSnapshot(ResourceScope Scope, long Revision, ReadOnlyMemory<byte> Manifest,
    IReadOnlyList<DeployedResource> Resources, IReadOnlyDictionary<ResourceOutputReference, string> Outputs)
{
    /// <summary>
    /// Gets removed resources whose providers have yet to confirm release, in their original apply order.
    /// </summary>
    public IReadOnlyList<DeployedResource> PendingReleases { get; init; } = [];
}

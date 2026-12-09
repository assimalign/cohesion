using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A deployed resource's ID and metadata.
/// </summary>
/// <param name="Id">The deployed resource ID.</param>
/// <param name="Metadata">The metadata from the last deployment.</param>
public sealed record ResourceSummary(ResourceId Id, IReadOnlyDictionary<string, string> Metadata);

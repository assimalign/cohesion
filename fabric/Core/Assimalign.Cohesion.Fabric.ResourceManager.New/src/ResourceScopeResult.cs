using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A deployed scope and its resource summaries.
/// </summary>
/// <param name="Scope">The deployed scope.</param>
/// <param name="Revision">The scope's current revision.</param>
/// <param name="Resources">The resources in apply order.</param>
public sealed record ResourceScopeResult(ResourceScope Scope, long Revision, IReadOnlyList<ResourceSummary> Resources);

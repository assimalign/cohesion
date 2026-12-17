namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A deployed scope and its current revision.
/// </summary>
/// <param name="Scope">The deployed scope.</param>
/// <param name="Revision">The scope's current revision.</param>
public sealed record ResourceScopeSummary(ResourceScope Scope, long Revision);

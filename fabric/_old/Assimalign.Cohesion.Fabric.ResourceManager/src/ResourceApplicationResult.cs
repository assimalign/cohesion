using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A deployed application and its resource summaries.
/// </summary>
/// <param name="Application">The deployed application.</param>
/// <param name="Revision">The application's current revision.</param>
/// <param name="Resources">The resources in apply order.</param>
public sealed record ResourceApplicationResult(ApplicationId Application, long Revision, IReadOnlyList<ResourceSummary> Resources);

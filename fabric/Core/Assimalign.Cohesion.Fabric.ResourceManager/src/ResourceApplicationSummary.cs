namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A deployed application and its current revision.
/// </summary>
/// <param name="Application">The deployed application.</param>
/// <param name="Revision">The application's current revision.</param>
public sealed record ResourceApplicationSummary(ApplicationId Application, long Revision);

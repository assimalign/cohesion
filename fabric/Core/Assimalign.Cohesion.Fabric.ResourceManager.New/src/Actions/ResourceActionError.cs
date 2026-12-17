namespace Assimalign.Cohesion.Fabric.ResourceManager.Actions;

/// <summary>
/// Describes a rejected action without changing the deployment.
/// </summary>
public sealed record ResourceActionError(string Code, string Message);

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The desired state read from a deployed application.
/// </summary>
/// <param name="Resource">The deployed resource.</param>
/// <param name="Revision">The application's revision when the resource was read.</param>
public sealed record ResourceReadResult(IResource Resource, long Revision);

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The desired state read from a deployed scope.
/// </summary>
/// <param name="Resource">The deployed resource.</param>
/// <param name="Revision">The scope's revision when the resource was read.</param>
public sealed record ResourceReadResult(Resource Resource, long Revision);

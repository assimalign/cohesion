namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Asks the resource manager to replace properties of one deployed resource.
/// </summary>
/// <param name="Resource">The resource to change.</param>
/// <param name="Revision">The deployment revision the caller read.</param>
/// <param name="Patch">The replacements to apply to the resource.</param>
public sealed record ResourceChangeRequest(ResourceAddress Resource, long Revision, ResourcePatchDocument Patch);

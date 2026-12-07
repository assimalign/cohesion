namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Provides the effective resource state and request to the action handler.
/// </summary>
/// <param name="Resource">The resource state to read while handling the request.</param>
/// <param name="Request">The action request dispatched by ResourceManager.</param>
public sealed record ResourceActionContext(IResource Resource, ResourceActionRequest Request);

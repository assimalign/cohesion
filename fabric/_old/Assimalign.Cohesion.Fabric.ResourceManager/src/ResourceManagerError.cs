namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A failure reported by a resource manager operation.
/// </summary>
/// <param name="Code">The programmatic error code.</param>
/// <param name="Message">The description of the failure.</param>
public sealed record ResourceManagerError(string Code, string Message);

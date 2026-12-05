namespace Assimalign.Cohesion.Fabric.Actions;

/// <summary>
/// A proposed replacement for a value in a resource spec.
/// </summary>
/// <param name="Path">The path to a field in the spec.</param>
/// <param name="Value">The replacement value in the resource's spec type.</param>
public sealed record ResourceSpecChange(string Path, object? Value);

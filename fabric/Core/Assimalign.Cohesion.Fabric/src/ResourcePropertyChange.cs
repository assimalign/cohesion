namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Names one property of a resource and the value that replaces it.
/// </summary>
/// <param name="Property">The name of the property in the resource's properties, such as <c>cors</c>.</param>
/// <param name="Value">The replacement value, in the property's own type.</param>
public sealed record ResourcePropertyChange(string Property, object? Value);

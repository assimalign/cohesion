namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes a single item in a properties view.
/// </summary>
/// <param name="Name">Property label.</param>
/// <param name="Value">Display value.</param>
public sealed record ToolProperty(string Name, string Value);

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes a single property in a properties view or tree item.
/// </summary>
/// <param name="Name">Property label.</param>
/// <param name="Value">Display value.</param>
public sealed record ToolProperty(string Name, string Value);

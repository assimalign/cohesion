namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Supplies one answer to a modal tool question.
/// </summary>
/// <param name="Value">Value sent with the command when the user chooses this answer.</param>
/// <param name="Label">Button text.</param>
public sealed record ToolChoice(string Value, string Label);

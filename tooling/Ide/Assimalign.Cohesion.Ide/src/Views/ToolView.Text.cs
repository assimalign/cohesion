namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Displays read-only, monospaced text with scrolling for long content.
/// </summary>
/// <param name="Text">Literal text to display.</param>
/// <param name="Language">Optional language identifier for the displayed text.</param>
public sealed record TextView(string Text, string? Language = null) : ToolView;

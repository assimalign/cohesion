namespace Assimalign.Cohesion.Ide;

/// <summary>Reports a problem in the current document.</summary>
/// <param name="Range">Affected text in the full document.</param>
/// <param name="Severity">Importance of the problem.</param>
/// <param name="Text">Message to display.</param>
/// <param name="Code">Optional parser diagnostic code.</param>
public sealed record LanguageDiagnostic(TextRange Range, ToolMessageSeverity Severity, string Text, string? Code = null);

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Provides a status or diagnostic that may refer to part of a document.
/// </summary>
/// <param name="Severity">Severity used to present this message.</param>
/// <param name="Text">Display text.</param>
/// <param name="ElapsedMs">Elapsed time in milliseconds.</param>
/// <param name="AffectedCount">Rows affected, when reported.</param>
/// <param name="Range">Source range in the full document.</param>
public sealed record ToolMessage(
    ToolMessageSeverity Severity,
    string Text,
    double? ElapsedMs = null,
    long? AffectedCount = null,
    TextRange? Range = null);

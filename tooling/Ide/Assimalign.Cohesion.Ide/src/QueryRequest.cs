namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Executes a document or a selected range against its bound resource.
/// </summary>
/// <remarks>
/// Send both offsets, or omit both when no editor position is available. Equal offsets
/// identify the caret. HTTP runs the request at the caret and Database runs the full script.
/// A nonempty selection is a half-open range in the original text.
/// </remarks>
/// <param name="Language">Language identifier used for routing.</param>
/// <param name="Text">Full, unmodified document text.</param>
/// <param name="TargetNodeId">Bound resource.</param>
/// <param name="SelectionStart">Inclusive UTF-16 selection start.</param>
/// <param name="SelectionEnd">Exclusive UTF-16 selection end.</param>
/// <param name="ContinueOnError">Whether to continue after a statement error or an HTTP transport failure.</param>
public sealed record QueryRequest(
    string Language,
    string Text,
    ToolNodeId TargetNodeId,
    int? SelectionStart = null,
    int? SelectionEnd = null,
    bool ContinueOnError = false);

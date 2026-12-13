using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes the shell updates resulting from a command.
/// </summary>
/// <param name="Panel">Panel to show or replace.</param>
/// <param name="Message">Status to present.</param>
/// <param name="ChangedNodes">Tree nodes to refresh.</param>
/// <param name="OpenDocument">Instruction to open a bound query document.</param>
public sealed record ToolCommandResult(
    ToolPanel? Panel = null,
    ToolMessage? Message = null,
    IReadOnlyList<ToolNodeId>? ChangedNodes = null,
    OpenDocumentView? OpenDocument = null);

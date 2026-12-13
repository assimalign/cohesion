using System.Text.Json;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Invokes a tool command with the arguments collected by the IDE.
/// </summary>
/// <param name="ToolId">Registered tool identifier.</param>
/// <param name="CommandId">Command to run.</param>
/// <param name="Arguments">JSON object containing the command arguments.</param>
/// <param name="NodeId">Tree target, when applicable.</param>
/// <param name="PanelId">Originating panel, when applicable.</param>
public sealed record ToolCommand(
    string ToolId,
    ToolActionId CommandId,
    JsonElement Arguments,
    ToolNodeId? NodeId = null,
    string? PanelId = null);

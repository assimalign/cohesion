namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Requests a panel from a tree action.
/// </summary>
/// <param name="ToolId">Registered tool identifier.</param>
/// <param name="NodeId">Target tree node.</param>
/// <param name="ActionId">Action to perform.</param>
public sealed record PanelOpen(string ToolId, ToolNodeId NodeId, ToolActionId ActionId);

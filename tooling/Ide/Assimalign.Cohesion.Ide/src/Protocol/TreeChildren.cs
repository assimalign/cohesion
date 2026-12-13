namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Requests the immediate children of a tree item.
/// </summary>
/// <param name="ToolId">Registered tool identifier.</param>
/// <param name="Parent">Parent node, or null to enumerate the roots.</param>
public sealed record TreeChildren(string ToolId, ToolNodeId? Parent = null);

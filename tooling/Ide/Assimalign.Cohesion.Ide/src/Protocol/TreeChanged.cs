using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Tells the shell to refresh a subtree.
/// </summary>
/// <param name="ToolId">Originating tool identifier.</param>
/// <param name="NodeId">Parent to refresh, or null for the root.</param>
public sealed record TreeChanged(
    string ToolId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ToolNodeId? NodeId);

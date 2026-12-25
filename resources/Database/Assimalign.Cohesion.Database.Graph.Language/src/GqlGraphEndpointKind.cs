namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// How an edge type endpoint matches the node at that end of an edge.
/// </summary>
public enum GqlGraphEndpointKind
{
    /// <summary>
    /// Any node, written <c>()</c>. The endpoint has no label.
    /// </summary>
    Any,
    /// <summary>
    /// A node that carries the label, written <c>(:Label)</c>. The label need not name a node type.
    /// </summary>
    Label,
    /// <summary>
    /// A node that carries the label of a node type, written <c>(:Label =&gt;)</c> or as the
    /// variable of a node declaration in the same body. The resulting graph type must declare
    /// that node type.
    /// </summary>
    NodeType,
}

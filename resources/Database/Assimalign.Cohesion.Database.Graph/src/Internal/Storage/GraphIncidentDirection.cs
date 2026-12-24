namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Direction of a relationship relative to an incident node.
/// </summary>
internal enum GraphIncidentDirection
{
    /// <summary>
    /// Either endpoint. Self-loops are returned once.
    /// </summary>
    Both,
    /// <summary>
    /// The node is the source endpoint.
    /// </summary>
    Outgoing,
    /// <summary>
    /// The node is the target endpoint.
    /// </summary>
    Incoming,
}

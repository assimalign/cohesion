using System.Collections.Generic;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Is the pattern that a query starts with.
/// </summary>
/// <remarks>
/// The database can start at every node of one pattern, and takes the one for which an index or the labels promise the fewest
/// entries. So the pattern gets the related entities that a condition looks for.
/// </remarks>
internal sealed class GraphPath
{
    /// <summary>
    /// Initializes a pattern with one node.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="hasLeft">Whether the pattern can also grow before this node.</param>
    public GraphPath(EntitySource node, bool hasLeft)
    {
        Nodes = [node];
        Text = node.Pattern;
        HasLeft = hasLeft;
    }

    /// <summary>
    /// Gets the nodes in the order of the pattern.
    /// </summary>
    public List<EntitySource> Nodes { get; }

    /// <summary>
    /// Gets whether the pattern can also grow before its first node.
    /// </summary>
    /// <remarks>
    /// The database starts at the first of two nodes with a known key, and that should be the entity of the query.
    /// </remarks>
    public bool HasLeft { get; }

    public string Text { get; private set; }

    /// <summary>
    /// Adds a node at one end.
    /// </summary>
    /// <param name="hop">The edge and the node.</param>
    /// <returns><see langword="false"/> when the edge does not start at an end.</returns>
    public bool TryAdd(GraphHop hop)
    {
        if (hop.Start.Name == Nodes[^1].Name)
        {
            Nodes.Add(hop.End);
            Text += hop.Text;
            return true;
        }

        if (HasLeft && hop.Start.Name == Nodes[0].Name)
        {
            Nodes.Insert(0, hop.End);
            Text = hop.Reversed + Text;
            return true;
        }

        return false;
    }

    // Without WALK, the database leaves out a path that has an edge twice, such as the one from a member who is their own mentor.
    public override string ToString() => $"MATCH {(Nodes.Count > 2 ? "WALK " : "")}{Text}";
}

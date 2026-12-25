using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Is one edge of a pattern with the node that it leads to.
/// </summary>
/// <param name="Start">The node before the edge.</param>
/// <param name="Edge">The text for the edge, such as <c>[e1:"LINES"]</c>.</param>
/// <param name="IsForward">Whether the edge leads from the start to the end, and not back.</param>
/// <param name="End">The node that it leads to.</param>
internal sealed record GraphHop(EntitySource Start, string Edge, bool IsForward, EntitySource End)
{
    /// <summary>
    /// Gets the text to write behind the start.
    /// </summary>
    public string Text => IsForward ? $"-{Edge}->{End.Pattern}" : $"<-{Edge}-{End.Pattern}";

    /// <summary>
    /// Gets the text to write before the start.
    /// </summary>
    public string Reversed => IsForward ? $"{End.Pattern}<-{Edge}-" : $"{End.Pattern}-{Edge}->";
}

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// The anchor of a MATCH that seeks an index with a value of the row.
/// </summary>
/// <param name="NodeIndex">The position of the node that the seek finds.</param>
/// <param name="Label">The label of the index.</param>
/// <param name="Property">The property of the index.</param>
/// <param name="Operand">The expression that the row evaluates to the value.</param>
/// <param name="Otherwise">The anchor for a row whose value cannot be sought.</param>
internal sealed record GraphRowAnchor(int NodeIndex, string? Label, string? Property, GqlExpression Operand, GraphAnchor Otherwise)
    : GraphAnchor(NodeIndex, Label, Property, Operand);

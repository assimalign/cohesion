using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// An immutable directed edge type with the labels its source and target nodes must carry.
/// </summary>
/// <remarks>
/// An empty endpoint label matches any node. A label that names a node type of the graph type is a
/// reference to that node type. The record stores labels only: whether a statement asked for a node
/// type is checked when the statement runs and is not kept.
/// </remarks>
internal sealed class GraphEdgeTypeDeclaration
{
    private GraphEdgeTypeDeclaration(string relationshipType, string sourceLabel, string targetLabel, IReadOnlyList<GraphPropertyTypeDeclaration> properties)
        => (RelationshipType, SourceLabel, TargetLabel, Properties) = (relationshipType, sourceLabel, targetLabel, properties);

    /// <summary>
    /// Gets the ordinal relationship type identifying members.
    /// </summary>
    public string RelationshipType { get; }
    /// <summary>
    /// Gets the label the source node must carry, or empty for any node.
    /// </summary>
    public string SourceLabel { get; }
    /// <summary>
    /// Gets the label the target node must carry, or empty for any node.
    /// </summary>
    public string TargetLabel { get; }
    /// <summary>
    /// Gets the declared edge properties.
    /// </summary>
    public IReadOnlyList<GraphPropertyTypeDeclaration> Properties { get; }

    /// <summary>
    /// Creates an edge declaration; node type references are resolved against the complete graph type.
    /// </summary>
    /// <param name="relationshipType">The relationship type.</param>
    /// <param name="sourceLabel">The label the source node must carry, or empty for any node.</param>
    /// <param name="targetLabel">The label the target node must carry, or empty for any node.</param>
    /// <param name="properties">Property declarations, or null for none.</param>
    /// <returns>The immutable edge type.</returns>
    /// <exception cref="ArgumentException">
    /// The relationship type is blank, an endpoint label is white space, or a property is null or repeated.
    /// </exception>
    public static GraphEdgeTypeDeclaration Create(string relationshipType, string sourceLabel, string targetLabel,
        IEnumerable<GraphPropertyTypeDeclaration>? properties = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relationshipType);
        ArgumentNullException.ThrowIfNull(sourceLabel);
        ArgumentNullException.ThrowIfNull(targetLabel);
        if (sourceLabel.Length != 0 && string.IsNullOrWhiteSpace(sourceLabel)) { throw new ArgumentException(ErrorMessages.GraphTypeRecordInvalid, nameof(sourceLabel)); }
        if (targetLabel.Length != 0 && string.IsNullOrWhiteSpace(targetLabel)) { throw new ArgumentException(ErrorMessages.GraphTypeRecordInvalid, nameof(targetLabel)); }
        return new(relationshipType, sourceLabel, targetLabel, GraphTypeDeclaration.CopyProperties(properties));
    }
}

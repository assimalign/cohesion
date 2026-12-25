using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// A directed edge element declaration in a graph-type command.
/// </summary>
/// <param name="Type">The relationship type.</param>
/// <param name="Source">The label the source node must carry, or empty for any node.</param>
/// <param name="Target">The label the target node must carry, or empty for any node.</param>
/// <param name="Properties">Scalar property declarations.</param>
public sealed record GqlGraphEdgeType(string Type, string Source, string Target, IReadOnlyList<GqlGraphPropertyType> Properties)
{
    /// <summary>
    /// Gets how the source endpoint matches a node. It defaults to any node for an empty
    /// source and to a label endpoint otherwise.
    /// </summary>
    public GqlGraphEndpointKind SourceKind { get; init; } = string.IsNullOrEmpty(Source) ? GqlGraphEndpointKind.Any : GqlGraphEndpointKind.Label;

    /// <summary>
    /// Gets how the target endpoint matches a node. It defaults to any node for an empty
    /// target and to a label endpoint otherwise.
    /// </summary>
    public GqlGraphEndpointKind TargetKind { get; init; } = string.IsNullOrEmpty(Target) ? GqlGraphEndpointKind.Any : GqlGraphEndpointKind.Label;
}

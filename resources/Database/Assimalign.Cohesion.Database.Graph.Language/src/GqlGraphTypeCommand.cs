using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>
/// A standalone alteration of the database's graph type or its mode.
/// </summary>
public sealed record GqlGraphTypeCommand
{
    /// <summary>
    /// Gets the declaration or mode operation.
    /// </summary>
    public GqlGraphTypeOperation Operation { get; init; }
    /// <summary>
    /// Gets the mode suffix of a declaration operation. True requests CLOSED, false requests OPEN,
    /// and null preserves the current mode. Standalone mode operations omit the suffix.
    /// </summary>
    public bool? IsClosed { get; init; }

    /// <summary>Gets the node declarations, or identifying labels for DROP.</summary>
    public IReadOnlyList<GqlGraphNodeType> Nodes { get; init; } = [];
    /// <summary>Gets the edge declarations, or relationship types for DROP.</summary>
    public IReadOnlyList<GqlGraphEdgeType> Edges { get; init; } = [];

    /// <summary>Renders canonical DDL, ordering all declarations and quoting every identifier.</summary>
    /// <returns>A reparsable ALTER CURRENT GRAPH TYPE statement.</returns>
    public override string ToString()
    {
        const string prefix = "ALTER CURRENT GRAPH TYPE ";
        if (Operation == GqlGraphTypeOperation.Close) { return prefix + "CLOSED"; }
        if (Operation == GqlGraphTypeOperation.Open) { return prefix + "OPEN"; }
        string body = prefix + Operation.ToString().ToUpperInvariant() + " {" + string.Join(", ",
            Nodes.OrderBy(node => node.Label, StringComparer.Ordinal).Select(node => "(:" + Quote(node.Label) + " =>" +
                (Operation == GqlGraphTypeOperation.Drop ? "" :
                    (node.ImpliedLabels.Count == 0 ? "" : " :" + string.Join(" & ", node.ImpliedLabels.Order(StringComparer.Ordinal).Select(Quote))) + Properties(node.Properties)) + ")")
            .Concat(Edges.OrderBy(edge => edge.Type, StringComparer.Ordinal).Select(edge =>
                Endpoint(edge.Source, edge.SourceKind) + "-[:" + Quote(edge.Type) + " =>" +
                (Operation == GqlGraphTypeOperation.Drop ? "" : Properties(edge.Properties)) + "]->" + Endpoint(edge.Target, edge.TargetKind)))) + "}";

        return IsClosed switch { true => body + " CLOSED", false => body + " OPEN", null => body };
    }

    // A node type endpoint keeps its marker. The variable form renders as the marker form.
    private static string Endpoint(string label, GqlGraphEndpointKind kind) => kind == GqlGraphEndpointKind.Any || label.Length == 0 ? "()"
        : "(:" + Quote(label) + (kind == GqlGraphEndpointKind.NodeType ? " =>)" : ")");

    private static string Properties(IReadOnlyList<GqlGraphPropertyType> properties) => properties.Count == 0 ? "" : " {" +
        string.Join(", ", properties.OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => Quote(property.Name) + " :: " +
            property.Type.ToString().ToUpperInvariant() + (property.Required ? " NOT NULL" : ""))) + "}";
    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

/// <summary>
/// The operations over the current graph type.
/// </summary>
public enum GqlGraphTypeOperation
{
    /// <summary>
    /// Replaces the complete type.
    /// </summary>
    Set,
    /// <summary>
    /// Adds new element types.
    /// </summary>
    Add,
    /// <summary>
    /// Replaces existing element declarations.
    /// </summary>
    Alter,
    /// <summary>
    /// Drops selected elements.
    /// </summary>
    Drop,
    /// <summary>
    /// Validates the stored data and closes the current type.
    /// </summary>
    Close,
    /// <summary>
    /// Opens the current type.
    /// </summary>
    Open,
}

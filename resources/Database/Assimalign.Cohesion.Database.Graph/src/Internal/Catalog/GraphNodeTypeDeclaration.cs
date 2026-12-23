using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>An immutable node type selected by its identifying label.</summary>
internal sealed class GraphNodeTypeDeclaration
{
    private GraphNodeTypeDeclaration(string identifyingLabel, IReadOnlyList<string> impliedLabels, IReadOnlyList<GraphPropertyTypeDeclaration> properties)
        => (IdentifyingLabel, ImpliedLabels, Properties) = (identifyingLabel, impliedLabels, properties);

    /// <summary>Gets the ordinal label identifying members of this type.</summary>
    public string IdentifyingLabel { get; }
    /// <summary>Gets the additional labels every member must already carry.</summary>
    public IReadOnlyList<string> ImpliedLabels { get; }
    /// <summary>
    /// Gets the properties declared by this node type.
    /// </summary>
    public IReadOnlyList<GraphPropertyTypeDeclaration> Properties { get; }

    /// <summary>
    /// Copy and sort the labels and properties in ordinal order for catalog encoding.
    /// </summary>
    public static GraphNodeTypeDeclaration Create(string identifyingLabel, IEnumerable<string>? impliedLabels = null,
        IEnumerable<GraphPropertyTypeDeclaration>? properties = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifyingLabel);
        string[] labels = (impliedLabels ?? []).ToArray();
        foreach (string label in labels) { ArgumentException.ThrowIfNullOrWhiteSpace(label, nameof(impliedLabels)); }
        if (labels.Contains(identifyingLabel, StringComparer.Ordinal) || labels.Distinct(StringComparer.Ordinal).Count() != labels.Length)
        { throw new ArgumentException(ErrorMessages.GraphTypeDuplicate, nameof(impliedLabels)); }
        return new(identifyingLabel, Array.AsReadOnly(labels.Order(StringComparer.Ordinal).ToArray()),
            GraphTypeDeclaration.CopyProperties(properties));
    }
}

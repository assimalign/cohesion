using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// One persisted catalog definition: exactly one of a label, a relationship type, a property key or
/// an index, named constraint or graph-type declaration, with the kind, identity, parent and name
/// the catalog keys its versions by.
/// </summary>
internal sealed record CatalogRecord
{
    // Only one variant is present. Keep the common property token inline.
    private readonly object? _definition;

    public CatalogRecord(GraphLabelMetadata? label = null, GraphRelationshipTypeMetadata? relationshipType = null,
        GraphPropertyKeyMetadata? property = null, GraphIndexMetadata? index = null, GraphConstraintMetadata? constraint = null,
        GraphTypeDeclaration? graphType = null, GraphNodeTypeDeclaration? nodeType = null, GraphEdgeTypeDeclaration? edgeType = null)
    {
        Property = property;
        _definition = (object?)graphType ?? (object?)nodeType ?? (object?)edgeType ?? (object?)label ?? (object?)relationshipType
            ?? (object?)index ?? constraint;
    }

    public GraphLabelMetadata? Label => _definition is GraphLabelMetadata label ? label : null;
    public GraphRelationshipTypeMetadata? RelationshipType => _definition is GraphRelationshipTypeMetadata type ? type : null;
    public GraphPropertyKeyMetadata? Property { get; }
    public GraphIndexMetadata? Index => _definition is GraphIndexMetadata index ? index : null;
    public GraphConstraintMetadata? Constraint => _definition is GraphConstraintMetadata constraint ? constraint : null;
    public GraphTypeDeclaration? GraphType => _definition as GraphTypeDeclaration;
    public GraphNodeTypeDeclaration? NodeType => _definition as GraphNodeTypeDeclaration;
    public GraphEdgeTypeDeclaration? EdgeType => _definition as GraphEdgeTypeDeclaration;

    internal byte Kind => _definition is GraphTypeDeclaration ? (byte)6 : _definition is GraphNodeTypeDeclaration ? (byte)7 : _definition is GraphEdgeTypeDeclaration ? (byte)8
        : Label is not null ? (byte)1 : RelationshipType is not null ? (byte)2
        : Constraint is not null ? (byte)5 : Property is not null ? (byte)3 : (byte)4;
    internal Guid Id => Kind >= 6 ? GraphCatalog.GraphTypeId : Label?.Id ?? RelationshipType?.Id ?? Property?.DefinitionId ?? Constraint?.DefinitionId ?? Index!.Value.DefinitionIds[0];
    internal Guid Parent => Kind is <= 2 or 6 ? Guid.Empty : Id;
    internal string Name => GraphType is not null ? "CURRENT" : NodeType?.IdentifyingLabel ?? EdgeType?.RelationshipType
        ?? Label?.Name ?? RelationshipType?.Name ?? Index?.Name ?? Constraint?.Name ?? Property!.Value.Name;
    internal DatabaseObjectOwner Owner => Label?.Owner ?? RelationshipType?.Owner ?? DatabaseObjectOwner.Adhoc;
    internal string? OwningSchema => Label?.OwningSchema ?? RelationshipType?.OwningSchema;
}

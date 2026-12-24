using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// One persisted catalog definition: exactly one of a label, a relationship type, a property key or
/// an index, named constraint, graph-type declaration or script, with the kind, identity, parent and name
/// the catalog keys its versions by.
/// </summary>
internal sealed record CatalogRecord
{
    // A property key is the only variant with no boxed definition. Its inline value
    // needs no nullable tag, leaving room for the owner without growing a decoded record.
    private readonly GraphPropertyKeyMetadata _property;
    private readonly object? _definition;

    public CatalogRecord(GraphLabelMetadata? label = null, GraphRelationshipTypeMetadata? relationshipType = null,
        GraphPropertyKeyMetadata? property = null, GraphIndexMetadata? index = null, GraphConstraintMetadata? constraint = null,
        GraphTypeDeclaration? graphType = null, GraphNodeTypeDeclaration? nodeType = null, GraphEdgeTypeDeclaration? edgeType = null,
        DatabaseObjectOwner owner = DatabaseObjectOwner.Adhoc, GraphScriptRecord? script = null)
    {
        _property = property.GetValueOrDefault();
        Owner = owner;
        _definition = (object?)graphType ?? (object?)nodeType ?? (object?)edgeType ?? (object?)label ?? (object?)relationshipType
            ?? (object?)index ?? (object?)constraint ?? script;
    }

    public GraphLabelMetadata? Label => _definition is GraphLabelMetadata label ? label : null;
    public GraphRelationshipTypeMetadata? RelationshipType => _definition is GraphRelationshipTypeMetadata type ? type : null;
    public GraphPropertyKeyMetadata? Property => _definition is null ? _property : null;
    public GraphIndexMetadata? Index => _definition is GraphIndexMetadata index ? index : null;
    public GraphConstraintMetadata? Constraint => _definition is GraphConstraintMetadata constraint ? constraint : null;
    public GraphTypeDeclaration? GraphType => _definition as GraphTypeDeclaration;
    public GraphNodeTypeDeclaration? NodeType => _definition as GraphNodeTypeDeclaration;
    public GraphEdgeTypeDeclaration? EdgeType => _definition as GraphEdgeTypeDeclaration;
    internal GraphScriptRecord? Script => _definition as GraphScriptRecord;

    internal byte Kind => _definition is GraphTypeDeclaration ? (byte)6 : _definition is GraphNodeTypeDeclaration ? (byte)7 : _definition is GraphEdgeTypeDeclaration ? (byte)8
        : Label is not null ? (byte)1 : RelationshipType is not null ? (byte)2
        : Constraint is not null ? (byte)5 : Property is not null ? (byte)3 : Script is not null ? (byte)9 : (byte)4;
    internal Guid Id => Kind >= 6 ? GraphCatalog.GraphTypeId : Label?.Id ?? RelationshipType?.Id ?? Property?.DefinitionId ?? Constraint?.DefinitionId ?? Index!.Value.DefinitionIds[0];
    internal Guid Parent => Kind is <= 2 or 6 ? Guid.Empty : Id;
    internal string Name => GraphType is not null ? "CURRENT" : NodeType?.IdentifyingLabel ?? EdgeType?.RelationshipType
        ?? Label?.Name ?? RelationshipType?.Name ?? Index?.Name ?? Constraint?.Name ?? Property?.Name ?? Script!.Name;
    internal DatabaseObjectOwner Owner { get; }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph;

public sealed partial class GraphSchema
{
    internal async ValueTask<DatabaseResult> ExecuteDdlAsync(GqlSchemaCommand command, IReadOnlyDictionary<string, object?>? parameters,
        Protocol.GraphQueryLimits? limits, Assimalign.Cohesion.Database.Language.Location? location, CancellationToken token)
    {
        if (command.GraphType is { } graphType)
        {
            await WriteAsync(async op =>
            {
                ParameterBindings.Normalize(parameters, name => new GraphPlanningException("CG01014",
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParameterCollision, name)), GraphCompositeValues.ValidateParameterTypes);
                if (graphType.Operation is GqlGraphTypeOperation.Close or GqlGraphTypeOperation.Open)
                {
                    await ChangeGraphTypeModeCoreAsync(op, graphType.Operation == GqlGraphTypeOperation.Close, token).ConfigureAwait(false);
                    return;
                }
                using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
                // Admit lowering buffers before constructing immutable declarations or mutation maps.
                foreach (var node in graphType.Nodes)
                {
                    token.ThrowIfCancellationRequested(); op.QueryBudget.Consume();
                    if (node is null || node.Label is null || node.ImpliedLabels is null || node.Properties is null)
                    { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
                    memory.Add(512L + node.Label.Length * 2L);
                    foreach (string label in node.ImpliedLabels)
                    {
                        op.QueryBudget.Consume();
                        if (label is null) { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
                        memory.Add(64L + label.Length * 2L);
                    }
                    foreach (var property in node.Properties) { AdmitProperty(property); }
                }
                foreach (var edge in graphType.Edges)
                {
                    token.ThrowIfCancellationRequested(); op.QueryBudget.Consume();
                    if (edge is null || edge.Type is null || edge.Source is null || edge.Target is null || edge.Properties is null)
                    { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
                    memory.Add(512L + (edge.Type.Length + edge.Source.Length + edge.Target.Length) * 2L);
                    foreach (var property in edge.Properties) { AdmitProperty(property); }
                }
                void AdmitProperty(GqlGraphPropertyType property)
                {
                    token.ThrowIfCancellationRequested(); op.QueryBudget.Consume();
                    if (property is null || property.Name is null || !Enum.IsDefined(property.Type))
                    { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
                    memory.Add(256L + property.Name.Length * 2L);
                }
                if (graphType.Operation == GqlGraphTypeOperation.Drop)
                {
                    var nodes = graphType.Nodes.Select(node => node.Label).ToHashSet(StringComparer.Ordinal);
                    var edges = graphType.Edges.Select(edge => edge.Type).ToHashSet(StringComparer.Ordinal);
                    await ChangeGraphTypeCoreAsync(op, (previous, budget) =>
                    {
                        if (nodes.Count == 0 && edges.Count == 0) { return previous; }
                        var remainingNodes = (previous?.NodeTypes ?? []).ToDictionary(node => node.IdentifyingLabel, StringComparer.Ordinal);
                        var remainingEdges = (previous?.EdgeTypes ?? []).ToDictionary(edge => edge.RelationshipType, StringComparer.Ordinal);
                        foreach (string name in nodes) { budget.Consume(); if (!remainingNodes.Remove(name)) { throw InvalidGraphTypeChange("DROP", name); } }
                        foreach (string name in edges) { budget.Consume(); if (!remainingEdges.Remove(name)) { throw InvalidGraphTypeChange("DROP", name); } }
                        return GraphType.Create(remainingNodes.Values, remainingEdges.Values);
                    }, token, closed: graphType.IsClosed).ConfigureAwait(false);
                }
                else
                {
                    GraphType type;
                    try
                    {
                        type = GraphType.Create(graphType.Nodes.Select(node => GraphNodeType.Create(node.Label, node.ImpliedLabels,
                                node.Properties.Select(property => GraphPropertyType.Create(property.Name, StorageType(property.Type), property.Required)))),
                            graphType.Edges.Select(edge => GraphEdgeType.Create(edge.Type, edge.Source, edge.Target,
                                edge.Properties.Select(property => GraphPropertyType.Create(property.Name, StorageType(property.Type), property.Required)))));
                    }
                    catch (ArgumentException)
                    { throw DatabaseException.CreateGraphFailure("CG03011", ErrorMessages.GraphTypeDuplicate); }
                    await ChangeGraphTypeCoreAsync(op, (previous, _) => graphType.Operation == GqlGraphTypeOperation.Set ? type :
                        MergeGraphTypes(previous, type, graphType.Operation == GqlGraphTypeOperation.Alter), token, type, graphType.IsClosed).ConfigureAwait(false);
                }
            }, token, limits, location).ConfigureAwait(false);
            return new GraphMutationResult(1, []);
        }
        long affected = 0;
        await WriteAsync(async op =>
        {
            ParameterBindings.Normalize(parameters, name => new GraphPlanningException("CG01014",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParameterCollision, name)), GraphCompositeValues.ValidateParameterTypes);
            string name = command.Name ?? GeneratedName(command);
            if (command.Kind is GqlSchemaObjectKind.Label or GqlSchemaObjectKind.RelationshipType)
            {
                bool relationship = command.Kind == GqlSchemaObjectKind.RelationshipType;
                var label = _database.Catalog.FindLabel(name, op.Context.Snapshot);
                var type = _database.Catalog.FindRelationshipType(name, op.Context.Snapshot);
                bool exists = relationship ? type is not null : label is not null;
                if (command.Drop)
                {
                    if (!exists) { if (command.IfExists) { return; } throw DatabaseException.CreateGraphFailure("CG01002", string.Format(CultureInfo.CurrentCulture,
                        relationship ? ErrorMessages.RelationshipTypeUnknown : ErrorMessages.GraphSchemaLabelDatabase, name)); }
                    if (relationship)
                    {
                        EnsureMutable(name, type!.Value.Owner, type.Value.OwningSchema, "DROP RELATIONSHIP TYPE");
                        await DropDefinitionCoreAsync(op, name, type.Value.Id, true, token).ConfigureAwait(false);
                    }
                    else
                    {
                        EnsureMutable(name, label!.Value.Owner, label.Value.OwningSchema, "DROP LABEL");
                        await DropDefinitionCoreAsync(op, name, label.Value.Id, false, token).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (exists)
                    {
                        if (command.IfExists) { return; }
                        throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaDefinitionDuplicate, name));
                    }
                    await EnsureDefinitionAsync(op, name, relationship, token).ConfigureAwait(false);
                }
            }
            else if (command.Drop)
            {
                bool exists = command.Kind == GqlSchemaObjectKind.Index
                    ? _database.Catalog.FindIndex(name, op.Context.Snapshot) is not null
                    : _database.Catalog.FindConstraint(name, op.Context.Snapshot) is not null;
                if (!exists && command.IfExists) { return; }
                if (command.Kind == GqlSchemaObjectKind.Index) { await DropIndexCoreAsync(op, name, token).ConfigureAwait(false); }
                else { await DropConstraintCoreAsync(op, name, token).ConfigureAwait(false); }
            }
            else
            {
                var snapshot = op.Context.Snapshot;
                var index = _database.Catalog.FindIndex(name, snapshot);
                var constraint = _database.Catalog.FindConstraint(name, snapshot);
                bool indexCommand = command.Kind == GqlSchemaObjectKind.Index;
                if (command.IfExists && (indexCommand ? index is not null : constraint is not null)) { return; }
                if (index is not null || constraint is not null)
                { throw DatabaseException.CreateGraphFailure("CG03008", string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaNameDuplicate, name)); }
                if (command.Method is GqlIndexMethod.Point or GqlIndexMethod.Vector)
                {
                    await CreateSinglePropertyIndexAsync(op, name, command, token).ConfigureAwait(false);
                    affected = 1;
                    return;
                }
                if (command.Method == GqlIndexMethod.FullText)
                {
                    await CreateFullTextAsync(op, name, command.FullText!, command.Relationship, token).ConfigureAwait(false);
                    affected = 1;
                    return;
                }
                Guid? owner = command.Relationship ? _database.Catalog.FindRelationshipType(command.Definition!, snapshot)?.Id
                    : _database.Catalog.FindLabel(command.Definition!, snapshot)?.Id;
                if (indexCommand)
                {
                    var kind = command.Method == GqlIndexMethod.Text ? GraphIndexKind.Text : GraphIndexKind.Exact;
                    if (command.IfExists && owner is { } id && _database.Catalog.GetIndexes(id, snapshot)
                        .Any(item => item.Properties[0] == command.Property && item.Kind == kind)) { return; }
                    await CreateIndexCoreAsync(op, command.Definition!, name, command.Property!, token, kind).ConfigureAwait(false);
                }
                else
                {
                    DatabaseType? scalar = command.Type is { } target ? StorageType(target) : null;
                    if (command.IfExists && owner is { } id && _database.Catalog.GetConstraints(id, snapshot)
                        .Any(item => item.PropertyKey == command.Property && item.Type == scalar)) { return; }
                    var definition = await EnsureDefinitionAsync(op, command.Definition!, command.Relationship, token).ConfigureAwait(false);
                    await CreateConstraintCoreAsync(op, new(definition, name, command.Property!, scalar), token).ConfigureAwait(false);
                }
            }
            affected = 1;
        }, token, limits, location).ConfigureAwait(false);
        return new GraphMutationResult(affected, []);
    }

    private async ValueTask DropDefinitionCoreAsync(GraphOperation op, string name, Guid id, bool relationship, CancellationToken token)
    {
        // Check every visible index before retiring any of its physical storage.
        var indexes = _database.Catalog.GetIndexesForDrop(id, op.Context.Snapshot);
        var latest = _database.LatestSnapshot(op.Context);
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        RefuseGraphTypeUse(op, name, relationship, memory);
        bool inUse = relationship
            ? _database.Store.StreamRelationshipTypes([name], latest, token, op.QueryBudget.Consume, memory.Add).Any()
            : _database.Store.StreamLabels([name], latest, token, op.QueryBudget.Consume, memory.Add).Any();
        if (inUse)
        {
            throw DatabaseException.CreateGraphFailure("CG03003", relationship
                ? ErrorMessages.DropRelationshipTypeAsyncDatabase : ErrorMessages.GraphSchemaDropLabelAsyncDatabase);
        }
        foreach (var index in indexes)
        {
            await DropPhysicalIndexAsync(op, index, token).ConfigureAwait(false);
        }
        if (relationship) { await _database.Catalog.DeleteRelationshipTypeAsync(id, op.Context, token).ConfigureAwait(false); }
        else { await _database.Catalog.DeleteLabelAsync(id, op.Context, token).ConfigureAwait(false); }
    }

    private async ValueTask<Guid> EnsureDefinitionAsync(GraphOperation op, string name, bool relationship, CancellationToken token)
    {
        if (relationship)
        {
            var type = _database.Catalog.FindRelationshipType(name, op.Context.Snapshot);
            if (type is null)
            {
                type = new GraphRelationshipTypeMetadata(Guid.NewGuid(), name);
                await _database.Catalog.SaveRelationshipTypeAsync(type.Value, op.Context, token).ConfigureAwait(false);
            }
            return type.Value.Id;
        }
        var label = _database.Catalog.FindLabel(name, op.Context.Snapshot);
        if (label is null)
        {
            label = new GraphLabelMetadata(Guid.NewGuid(), name);
            await _database.Catalog.SaveLabelAsync(label.Value, op.Context, token).ConfigureAwait(false);
        }
        return label.Value.Id;
    }

    private static DatabaseType StorageType(GqlSchemaPropertyType type) => type switch
    {
        GqlSchemaPropertyType.Int32 => DatabaseType.Int32, GqlSchemaPropertyType.Int64 => DatabaseType.Int64,
        GqlSchemaPropertyType.Float32 => DatabaseType.Float32, GqlSchemaPropertyType.Float64 => DatabaseType.Float64,
        GqlSchemaPropertyType.Decimal => DatabaseType.Decimal, GqlSchemaPropertyType.String => DatabaseType.String,
        GqlSchemaPropertyType.Boolean => DatabaseType.Boolean, GqlSchemaPropertyType.Int8 => DatabaseType.Int8,
        GqlSchemaPropertyType.Int16 => DatabaseType.Int16,
        GqlSchemaPropertyType.Point => DatabaseType.Geometry, GqlSchemaPropertyType.Vector => DatabaseType.Vector,
        _ => throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ConstraintTypeUnsupported, type)),
    };

    private static void ValidatePropertyType(DatabaseType? type)
    {
        if (type is { } scalar && !GraphDatabase.SupportsPropertyType(scalar))
        { throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaSavePropertyKeyAsyncDatabase, scalar)); }
    }

    private static string GeneratedName(GqlSchemaCommand command)
    {
        // Length-prefixed UTF-8 fields avoid delimiter ambiguities; aliases and variables do not affect identity.
        string Field(string value) => Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture) + ":" + value;
        if (command.Method == GqlIndexMethod.Point)
        {
            var extent = GraphPointExtent.From(command.CartesianMin, command.CartesianMax);
            string Coordinate(double value) => Field(value == 0 ? "0" : value.ToString("R", CultureInfo.InvariantCulture));
            string fields = Field("Point") + Field(command.Relationship ? "relationship" : "node") +
                Field(command.Definition!) + Field(command.Property!) +
                Coordinate(extent.MinX) + Coordinate(extent.MinY) + Coordinate(extent.MaxX) + Coordinate(extent.MaxY);
            return "index_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fields)));
        }
        if (command.Method == GqlIndexMethod.Vector)
        {
            string fields = Field("Vector") + Field(command.Relationship ? "relationship" : "node") +
                Field(command.Definition!) + Field(command.Property!) +
                Field(command.Dimension!.Value.ToString(CultureInfo.InvariantCulture)) + Field(command.Similarity ?? "cosine");
            return "index_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fields)));
        }
        if (command.Method == GqlIndexMethod.FullText)
        {
            var index = command.FullText!;
            string fields = Field("FullText") + Field(command.Relationship ? "relationship" : "node") +
                Field(index.Analyzer ?? "simple") + Field(index.LabelsOrTypes.Count.ToString(CultureInfo.InvariantCulture)) +
                string.Concat(index.LabelsOrTypes.Select(Field)) + string.Concat(index.Properties.Select(Field));
            return "index_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fields)));
        }
        string identity = Field(command.Kind.ToString()) + Field(command.Relationship ? "relationship" : "node") +
            Field(command.Definition ?? "") + Field(command.Property ?? "") + Field(command.Method == GqlIndexMethod.Text ? "text" : command.Type?.ToString() ?? "exists");
        return command.Kind.ToString().ToLowerInvariant() + "_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private async ValueTask CreateSinglePropertyIndexAsync(GraphOperation op, string name, GqlSchemaCommand command,
        CancellationToken token)
    {
        var budget = op.QueryBudget!;
        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(768);
        budget.Consume();
        var id = await EnsureDefinitionAsync(op, command.Definition!, command.Relationship, token).ConfigureAwait(false);
        _database.Store.AfterTextIndexMutation?.Invoke("owner");
        var element = command.Relationship ? GraphIndexElementKind.Relationship : GraphIndexElementKind.Node;
        var metadata = command.Method == GqlIndexMethod.Point
            ? new GraphIndexMetadata(name, GraphIndexKind.Point, element, [id], [command.Property!], null,
                extent: GraphPointExtent.From(command.CartesianMin, command.CartesianMax))
            : new GraphIndexMetadata(name, GraphIndexKind.Vector, element, [id], [command.Property!], null,
                command.Dimension, command.Similarity == "euclidean" ? GraphVectorSimilarity.Euclidean : GraphVectorSimilarity.Cosine);
        await _database.Catalog.SaveIndexCoreAsync(metadata, op.Context, token).ConfigureAwait(false);
        _database.Store.AfterTextIndexMutation?.Invoke("catalog");
        budget.Consume();
        if (!_database.Catalog.GetDeclaredPropertyKeys(id, op.Context.Snapshot).Any(key => key.Name == command.Property))
        { await _database.Catalog.SavePropertyKeyAsync(new(id, command.Property!), op.Context, token).ConfigureAwait(false); }
        _database.Store.AfterTextIndexMutation?.Invoke("property");
        if (metadata.Kind == GraphIndexKind.Point)
        {
            await _database.Store.CreatePointIndexAsync(name, command.Definition!, command.Relationship,
                op.Context, budget.Consume, memory.Add, token).ConfigureAwait(false);
            return;
        }
        await _database.Store.CreateVectorAsync(name, command.Definition!, command.Relationship, command.Dimension!.Value,
            GraphVectors.Metric(metadata), op.Context, budget.Consume, memory.Add, token).ConfigureAwait(false);
    }

    private async ValueTask CreateFullTextAsync(GraphOperation op, string name, GqlFullTextIndex target,
        bool relationship, CancellationToken token)
    {
        var analyzer = GraphDatabase.Analyzer(target.Analyzer);
        if (target.Properties.Count > GraphCatalogCodec.MaxFullTextProperties)
        { throw DatabaseException.CreateGraphFailure("CG02009", ErrorMessages.FullTextFields); }
        var budget = op.QueryBudget!;
        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(512L + 128L * (target.LabelsOrTypes.Count + target.Properties.Count));
        var ids = new Guid[target.LabelsOrTypes.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            budget.Consume();
            ids[i] = await EnsureDefinitionAsync(op, target.LabelsOrTypes[i], relationship, token).ConfigureAwait(false);
            _database.Store.AfterTextIndexMutation?.Invoke("owner");
        }
        var metadata = new GraphIndexMetadata(name, GraphIndexKind.FullText,
            relationship ? GraphIndexElementKind.Relationship : GraphIndexElementKind.Node, ids, target.Properties.ToArray(), analyzer.Descriptor.Name);
        await _database.Catalog.SaveIndexCoreAsync(metadata, op.Context, token).ConfigureAwait(false);
        _database.Store.AfterTextIndexMutation?.Invoke("catalog");
        foreach (var id in ids)
        {
            var keys = _database.Catalog.GetDeclaredPropertyKeys(id, op.Context.Snapshot);
            foreach (var key in metadata.Properties)
            {
                budget.Consume();
                if (!keys.Any(item => item.Name == key))
                { await _database.Catalog.SavePropertyKeyAsync(new(id, key), op.Context, token).ConfigureAwait(false); }
                _database.Store.AfterTextIndexMutation?.Invoke("property");
            }
        }
        await _database.Store.CreateFullTextAsync(name, target.LabelsOrTypes, relationship, op.Context,
            budget.Consume, memory.Add, token).ConfigureAwait(false);
    }

    private async ValueTask CreateIndexCoreAsync(GraphOperation op, string label, string name, string propertyKey,
        CancellationToken cancellationToken, GraphIndexKind kind = GraphIndexKind.Exact)
    {
        bool text = kind == GraphIndexKind.Text;
        var metadata = await EnsureDefinitionAsync(op, label, false, cancellationToken).ConfigureAwait(false);
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("label"); }
        if (_database.Catalog.FindIndex(name, op.Context.Snapshot) is not null ||
            _database.Catalog.FindConstraint(name, op.Context.Snapshot) is not null)
        {
            string message = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaNameDuplicate, name);
            throw new DatabaseException(message, [new Types.Diagnostic
            { Code = "CG03008", Message = message, Severity = Types.DiagnosticSeverity.Error }]);
        }
        await _database.Catalog.SaveIndexAsync(new GraphIndexMetadata(metadata, name, propertyKey, kind), op.Context, cancellationToken).ConfigureAwait(false);
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("catalog"); }
        if (!_database.Catalog.GetDeclaredPropertyKeys(metadata, op.Context.Snapshot).Any(key => key.Name == propertyKey))
        { await _database.Catalog.SavePropertyKeyAsync(new(metadata, propertyKey), op.Context, cancellationToken).ConfigureAwait(false); }
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("property"); }
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        await _database.Store.CreateIndexAsync(label, propertyKey, op.Context, op.QueryBudget.Consume, memory.Add, cancellationToken, text).ConfigureAwait(false);
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("tree"); }
    }

    private async ValueTask CreateConstraintCoreAsync(GraphOperation op, GraphConstraintMetadata constraint, CancellationToken cancellationToken)
    {
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        await _database.Catalog.CreateConstraintAsync(constraint, op.Context, cancellationToken, op.QueryBudget.Consume, memory.Add).ConfigureAwait(false);
        var latest = _database.LatestSnapshot(op.Context);
        var label = _database.Catalog.FindLabel(constraint.DefinitionId, latest);
        string owner = label?.Name ?? _database.Catalog.FindRelationshipType(constraint.DefinitionId, latest)!.Value.Name;
        var property = new GraphPropertyKeyMetadata(constraint.DefinitionId, constraint.PropertyKey, constraint.Type, constraint.Type is null);
        ValidateExistingProperty(op, latest, property, owner, label is null, constraint.Name, memory, cancellationToken);
    }

    private void ValidateExistingProperty(GraphOperation op, Transactions.TransactionSnapshot latest, GraphPropertyKeyMetadata key, string owner,
        bool relationship, string? constraint, GraphMemoryOwner memory, CancellationToken token)
    {
        var budget = op.QueryBudget!;
        if (relationship)
        {
            foreach (var edge in _database.Store.StreamRelationshipTypes([owner], latest, token, budget.Consume, memory.Add))
            {
                try { Validate(op.Updates.AssignExisting(edge, token)); }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw Violation(ErrorMessages.ExistingGraphRelationship, edge.Id, error); }
            }
        }
        else
        {
            foreach (var node in _database.Store.StreamLabels([owner], latest, token, budget.Consume, memory.Add))
            {
                token.ThrowIfCancellationRequested();
                try { Validate(op.Updates.AssignExisting(node, token)); }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw Violation(ErrorMessages.ExistingGraphNode, node.Id, error); }
            }
        }

        void Validate(IReadOnlyDictionary<string, object?> properties)
            => GraphNumberAssignment.Validate(properties, owner, key.Name, key.Type, key.Required);

        DatabaseException Violation(string format, ulong id, DatabaseException error)
        {
            if (constraint is null) { return ExistingViolation(format, id, error, "CG03003"); }
            string detail = string.Format(CultureInfo.CurrentCulture, format, id, error.Diagnostics[0].Message);
            return DatabaseException.CreateGraphFailure("CG03010", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ConstraintDataViolation, constraint, detail));
        }
    }

    private async ValueTask DropConstraintCoreAsync(GraphOperation op, string name, CancellationToken cancellationToken)
    {
        if (_database.Catalog.FindConstraint(name, op.Context.Snapshot) is null) { throw Missing("Constraint", name); }
        await _database.Catalog.DeleteConstraintAsync(name, op.Context, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask DropIndexCoreAsync(GraphOperation op, string name, CancellationToken cancellationToken)
    {
        var index = _database.Catalog.FindIndex(name, op.Context.Snapshot) ?? throw Missing("Index", name);
        // Catalog performs ownership and stale-snapshot checks before the physical drop.
        await _database.Catalog.DeleteIndexAsync(index.DefinitionIds[0], name, op.Context, cancellationToken).ConfigureAwait(false);
        if (index.Kind != GraphIndexKind.Exact) { _database.Store.AfterTextIndexMutation?.Invoke("drop-catalog"); }
        await DropPhysicalIndexAsync(op, index, cancellationToken).ConfigureAwait(false);
        if (index.Kind != GraphIndexKind.Exact) { _database.Store.AfterTextIndexMutation?.Invoke("drop-tree"); }
    }

    private async ValueTask DropPhysicalIndexAsync(GraphOperation op, GraphIndexMetadata index, CancellationToken token)
    {
        if (index.Kind is not (GraphIndexKind.Exact or GraphIndexKind.Text))
        {
            ulong revision = index.Kind switch
            {
                GraphIndexKind.FullText => 2,
                GraphIndexKind.Vector => 3,
                GraphIndexKind.Point => 4,
                _ => throw DatabaseException.CreateGraphFailure("CG06006", ErrorMessages.TextIndexKindInvalid),
            };
            await _database.Store.DropSearchIndexAsync(index.Name, revision, op.Context, token).ConfigureAwait(false);
            return;
        }
        var label = _database.Catalog.FindLabel(index.DefinitionIds[0], op.Context.Snapshot)!.Value;
        await _database.Store.DropIndexAsync(label.Name, index.Properties[0], op.Context, token, index.Kind == GraphIndexKind.Text).ConfigureAwait(false);
    }

}

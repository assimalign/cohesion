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
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphSchemaExecutor
{
    private readonly GraphDatabase _database;
    private readonly GraphDatabaseSession _session;

    internal GraphSchemaExecutor(GraphDatabaseSession session)
    {
        _database = session.Database;
        _session = session;
    }

    internal async ValueTask<DatabaseResult> ExecuteAsync(GqlSchemaCommand command, IReadOnlyDictionary<string, object?>? parameters,
        Protocol.GraphQueryLimits? limits, Assimalign.Cohesion.Database.Language.Location? location, CancellationToken token)
    {
        long affected = await _database.RunAsync(_session, async op =>
        {
            if (_session.CurrentTransaction is not null)
            { throw DatabaseException.CreateGraphFailure("CG04025", ErrorMessages.SchemaExplicitTransaction); }
            _session.StartQueryBudget(op, limits, location);
            await _database.LockWriterAsync(op, token).ConfigureAwait(false);
            ParameterBindings.Normalize(parameters, name => new GraphPlanningException("CG01014",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParameterCollision, name)), GraphCompositeValues.ValidateParameterTypes);
            long count;
            if (command.GraphType is { } graphType)
            {
                await ExecuteGraphTypeAsync(op, graphType, location, token).ConfigureAwait(false);
                count = 1;
            }
            else
            {
                count = await ExecuteDefinitionAsync(op, command, token).ConfigureAwait(false);
            }
            if (op.Updates.HasAssignments) { await op.Updates.PublishAsync(token).ConfigureAwait(false); }
            return count;
        }, token).ConfigureAwait(false);
        return new GraphMutationResult(affected, []);
    }

    private async ValueTask<long> ExecuteDefinitionAsync(GraphOperation op, GqlSchemaCommand command, CancellationToken token)
    {
        var snapshot = op.Context.Snapshot;
        string name = command.Name ?? GeneratedName(command);
        if (command.Kind is GqlSchemaObjectKind.Label or GqlSchemaObjectKind.RelationshipType)
        {
            bool relationship = command.Kind == GqlSchemaObjectKind.RelationshipType;
            var label = relationship ? null : _database.Catalog.FindLabel(name, snapshot);
            var type = relationship ? _database.Catalog.FindRelationshipType(name, snapshot) : null;
            bool exists = relationship ? type is not null : label is not null;
            if (command.Drop)
            {
                if (!exists)
                {
                    if (command.IfExists) { return 0; }
                    string message = relationship ? ErrorMessages.RelationshipTypeUnknown : ErrorMessages.LabelUnknown;
                    throw DatabaseException.CreateGraphFailure("CG01002", string.Format(CultureInfo.CurrentCulture, message, name));
                }
                if (relationship)
                {
                    EnsureMutable(name, type!.Value.Owner, type.Value.OwningSchema, "DROP RELATIONSHIP TYPE");
                    await DropDefinitionAsync(op, name, type.Value.Id, true, token).ConfigureAwait(false);
                }
                else
                {
                    EnsureMutable(name, label!.Value.Owner, label.Value.OwningSchema, "DROP LABEL");
                    await DropDefinitionAsync(op, name, label.Value.Id, false, token).ConfigureAwait(false);
                }
            }
            else
            {
                if (exists)
                {
                    if (command.IfExists) { return 0; }
                    throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaDefinitionDuplicate, name));
                }
                await SaveDefinitionAsync(op, name, relationship, token).ConfigureAwait(false);
            }
            return 1;
        }
        if (command.Drop)
        {
            if (command.Kind == GqlSchemaObjectKind.Index)
            {
                var index = _database.Catalog.FindIndex(name, snapshot);
                if (index is null)
                {
                    if (command.IfExists) { return 0; }
                    throw Missing("Index", name);
                }
                await DropIndexAsync(op, index.Value, token).ConfigureAwait(false);
            }
            else
            {
                if (_database.Catalog.FindConstraint(name, snapshot) is null)
                {
                    if (command.IfExists) { return 0; }
                    throw Missing("Constraint", name);
                }
                await _database.Catalog.DeleteConstraintAsync(name, op.Context, token).ConfigureAwait(false);
            }
            return 1;
        }
        bool indexCommand = command.Kind == GqlSchemaObjectKind.Index;
        if (_database.Catalog.FindSchemaRule(name, snapshot) is { } existing)
        {
            if (command.IfExists && indexCommand == (existing.Record.Index is not null)) { return 0; }
            throw DatabaseException.CreateGraphFailure("CG03008", string.Format(CultureInfo.CurrentCulture, ErrorMessages.SchemaNameDuplicate, name));
        }
        if (command.Method is GqlIndexMethod.Point or GqlIndexMethod.Vector)
        {
            await CreateSinglePropertyIndexAsync(op, name, command, token).ConfigureAwait(false);
            return 1;
        }
        if (command.Method == GqlIndexMethod.FullText)
        {
            await CreateFullTextAsync(op, name, command.FullText!, command.Relationship, token).ConfigureAwait(false);
            return 1;
        }
        Guid? owner = command.Relationship ? _database.Catalog.FindRelationshipType(command.Definition!, snapshot)?.Id
            : _database.Catalog.FindLabel(command.Definition!, snapshot)?.Id;
        if (indexCommand)
        {
            var kind = command.Method == GqlIndexMethod.Text ? GraphIndexKind.Text : GraphIndexKind.Exact;
            if (command.IfExists && owner is { } id && _database.Catalog.GetIndexes(id, snapshot)
                .Any(item => item.Properties[0] == command.Property && item.Kind == kind)) { return 0; }
            var definition = owner ?? await SaveDefinitionAsync(op, command.Definition!, false, token).ConfigureAwait(false);
            await CreateIndexAsync(op, definition, command.Definition!, name, command.Property!, token, kind).ConfigureAwait(false);
        }
        else
        {
            DatabaseType? scalar = command.Type is { } target ? StorageType(target) : null;
            if (command.IfExists && owner is { } id && _database.Catalog.GetConstraints(id, snapshot)
                .Any(item => item.PropertyKey == command.Property && item.Type == scalar)) { return 0; }
            var definition = owner ?? await SaveDefinitionAsync(op, command.Definition!, command.Relationship, token).ConfigureAwait(false);
            await CreateConstraintAsync(op, new(definition, name, command.Property!, scalar), command.Definition!,
                command.Relationship, token).ConfigureAwait(false);
        }
        return 1;
    }

    private static DatabaseException Missing(string kind, string name)
    {
        string message = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaNameMissing, kind, name);
        return new DatabaseException(message, [new Types.Diagnostic
        { Code = "CG01021", Message = message, Severity = Types.DiagnosticSeverity.Error }]);
    }

    private static void EnsureMutable(string name, DatabaseObjectOwner owner, string? schema, string operation)
    {
        if (owner == DatabaseObjectOwner.Schema) { throw new DatabaseObjectLockedException(name, schema!, operation); }
    }

    private async ValueTask DropDefinitionAsync(GraphOperation op, string name, Guid id, bool relationship, CancellationToken token)
    {
        // Check every visible index before retiring any of its physical storage.
        var indexes = _database.Catalog.GetIndexesForDrop(id, op.Context.Snapshot);
        var latest = _database.LatestSnapshot(op.Context);
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        _database.Catalog.RefuseGraphTypeUse(name, relationship, op.Context.Snapshot, op.QueryBudget.Consume, memory.Add);
        bool inUse = relationship
            ? _database.Store.StreamRelationshipTypes([name], latest, token, op.QueryBudget.Consume, memory.Add).Any()
            : _database.Store.StreamLabels([name], latest, token, op.QueryBudget.Consume, memory.Add).Any();
        if (inUse)
        {
            throw DatabaseException.CreateGraphFailure("CG03003", relationship
                ? ErrorMessages.RelationshipTypeInUse : ErrorMessages.LabelInUse);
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
        Guid? id = relationship ? _database.Catalog.FindRelationshipType(name, op.Context.Snapshot)?.Id
            : _database.Catalog.FindLabel(name, op.Context.Snapshot)?.Id;
        return id ?? await SaveDefinitionAsync(op, name, relationship, token).ConfigureAwait(false);
    }

    private async ValueTask<Guid> SaveDefinitionAsync(GraphOperation op, string name, bool relationship, CancellationToken token)
    {
        Guid id = Guid.NewGuid();
        if (relationship)
        {
            await _database.Catalog.SaveRelationshipTypeAsync(new(id, name), op.Context, token).ConfigureAwait(false);
        }
        else
        {
            await _database.Catalog.SaveLabelAsync(new(id, name), op.Context, token).ConfigureAwait(false);
        }
        return id;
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
        await _database.Catalog.SaveIndexAsync(metadata, op.Context, token).ConfigureAwait(false);
        _database.Store.AfterTextIndexMutation?.Invoke("catalog");
        budget.Consume();
        if (!_database.Catalog.HasPropertyKey(id, command.Property!, op.Context.Snapshot))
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
        await _database.Catalog.SaveIndexAsync(metadata, op.Context, token).ConfigureAwait(false);
        _database.Store.AfterTextIndexMutation?.Invoke("catalog");
        foreach (var id in ids)
        {
            foreach (var key in metadata.Properties)
            {
                budget.Consume();
                if (!_database.Catalog.HasPropertyKey(id, key, op.Context.Snapshot))
                { await _database.Catalog.SavePropertyKeyAsync(new(id, key), op.Context, token).ConfigureAwait(false); }
                _database.Store.AfterTextIndexMutation?.Invoke("property");
            }
        }
        await _database.Store.CreateFullTextAsync(name, target.LabelsOrTypes, relationship, op.Context,
            budget.Consume, memory.Add, token).ConfigureAwait(false);
    }

    private async ValueTask CreateIndexAsync(GraphOperation op, Guid id, string label, string name, string propertyKey,
        CancellationToken cancellationToken, GraphIndexKind kind)
    {
        bool text = kind == GraphIndexKind.Text;
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("label"); }
        await _database.Catalog.SaveIndexAsync(new GraphIndexMetadata(id, name, propertyKey, kind), op.Context, cancellationToken).ConfigureAwait(false);
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("catalog"); }
        if (!_database.Catalog.HasPropertyKey(id, propertyKey, op.Context.Snapshot))
        { await _database.Catalog.SavePropertyKeyAsync(new(id, propertyKey), op.Context, cancellationToken).ConfigureAwait(false); }
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("property"); }
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        await _database.Store.CreateIndexAsync(label, propertyKey, op.Context, op.QueryBudget.Consume, memory.Add, cancellationToken, text).ConfigureAwait(false);
        if (text) { _database.Store.AfterTextIndexMutation?.Invoke("tree"); }
    }

    private async ValueTask CreateConstraintAsync(GraphOperation op, GraphConstraintMetadata constraint, string owner,
        bool relationship, CancellationToken token)
    {
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        await _database.Catalog.CreateConstraintAsync(constraint, op.Context, token, op.QueryBudget.Consume, memory.Add).ConfigureAwait(false);
        var latest = _database.LatestSnapshot(op.Context);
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
            => GraphNumberAssignment.Validate(properties, owner, constraint.PropertyKey, constraint.Type, constraint.Type is null);

        DatabaseException Violation(string format, ulong id, DatabaseException error)
        {
            string detail = string.Format(CultureInfo.CurrentCulture, format, id, error.Diagnostics[0].Message);
            return DatabaseException.CreateGraphFailure("CG03010", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ConstraintDataViolation, constraint.Name, detail));
        }
    }

    private async ValueTask DropIndexAsync(GraphOperation op, GraphIndexMetadata index, CancellationToken cancellationToken)
    {
        // Catalog performs ownership and stale-snapshot checks before the physical drop.
        await _database.Catalog.DeleteIndexAsync(index.DefinitionIds[0], index.Name, op.Context, cancellationToken).ConfigureAwait(false);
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

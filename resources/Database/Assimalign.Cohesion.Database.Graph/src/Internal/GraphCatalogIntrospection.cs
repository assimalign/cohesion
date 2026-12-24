using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphCatalogIntrospection
{
    internal static DatabaseResult Execute(GraphDatabase database, GraphOperation operation,
        GqlQueryExpression query, GqlCatalogSurface surface, CancellationToken token)
    {
        // A hand-built AST must obey the same read-only rule as a parsed SHOW statement.
        if (query.Creates.Count != 0 || query.DeleteVariables.Count != 0 || query.DetachDelete ||
            query.Stages.Any(stage => stage is GqlInsertStage or GqlDeleteStage || stage?.ContainsWrites(onlyInsideCalls: true) == true))
        {
            throw new GraphPlanningException("CG00007", ErrorMessages.IntrospectionExecuteGraphPlanning, query.Location);
        }
        if (query.Stages.Count != 0 || query.MatchClauses is null || query.MatchClauses.Count != 0 || query.Projections.Count != 0 ||
            query.ReturnStar || query.SetQuantifier != GqlSetQuantifier.All || query.OrderBy is null ||
            query.OrderBy.Count != 0 || query.Offset is not null || query.Limit is not null)
        {
            throw new GraphPlanningException("CG05001", ErrorMessages.IntrospectionExecuteGraphPlanning2, query.Location);
        }

        var columns = Columns(surface);
        var rows = new List<object?[]>();
        var snapshot = operation.Context.Snapshot;
        var catalog = database.Catalog;
        string name = database.Name.ToString();
        if (surface == GqlCatalogSurface.CurrentGraphType)
        {
            using var memory = new GraphMemoryOwner(operation.QueryBudget!.Memory);
            var declaration = catalog.GetGraphType(snapshot, memory.Add);
            if (declaration is not null)
            {
                memory.Add(1024L + declaration.NodeTypes.Sum(node => 512L + node.ImpliedLabels.Count * 64L + node.Properties.Count * 256L) +
                    declaration.EdgeTypes.Sum(edge => 512L + edge.Properties.Count * 256L));
                foreach (var node in declaration.NodeTypes) { token.ThrowIfCancellationRequested(); operation.QueryBudget.Consume(); }
                foreach (var edge in declaration.EdgeTypes) { token.ThrowIfCancellationRequested(); operation.QueryBudget.Consume(); }
                var command = new GqlGraphTypeCommand
                {
                    Operation = GqlGraphTypeOperation.Set,
                    IsClosed = declaration.IsClosed ? true : null,
                    Nodes = declaration.NodeTypes.Select(node => new GqlGraphNodeType(node.IdentifyingLabel, node.ImpliedLabels,
                        node.Properties.Select(Property).ToArray())).ToArray(),
                    Edges = declaration.EdgeTypes.Select(edge => new GqlGraphEdgeType(edge.RelationshipType, edge.SourceNodeType, edge.TargetNodeType,
                        edge.Properties.Select(Property).ToArray())).ToArray(),
                };
                rows.Add([name, declaration.IsClosed ? "CLOSED" : "OPEN", command.ToString()]);
            }
            return new GraphQueryResult(columns, rows);
            GqlGraphPropertyType Property(GraphPropertyTypeDeclaration property)
            {
                token.ThrowIfCancellationRequested(); operation.QueryBudget.Consume();
                var type = property.Type switch
                {
                    DatabaseType.Boolean => GqlSchemaPropertyType.Boolean,
                    DatabaseType.Int8 => GqlSchemaPropertyType.Int8,
                    DatabaseType.Int16 => GqlSchemaPropertyType.Int16,
                    DatabaseType.Int32 => GqlSchemaPropertyType.Int32,
                    DatabaseType.Int64 => GqlSchemaPropertyType.Int64,
                    DatabaseType.Float32 => GqlSchemaPropertyType.Float32,
                    DatabaseType.Float64 => GqlSchemaPropertyType.Float64,
                    DatabaseType.Decimal => GqlSchemaPropertyType.Decimal,
                    DatabaseType.Geometry => GqlSchemaPropertyType.Point,
                    DatabaseType.Vector => GqlSchemaPropertyType.Vector,
                    DatabaseType.String => GqlSchemaPropertyType.String,
                    _ => throw DatabaseException.CreateGraphFailure("CG03003", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        ErrorMessages.ConstraintTypeUnsupported, property.Type)),
                };
                return new(property.Name, type, property.Required);
            }
        }
        foreach (var label in catalog.GetLabels(snapshot))
        {
            token.ThrowIfCancellationRequested();
            if (surface == GqlCatalogSurface.Labels) { rows.Add([name, label.Id, label.Name]); }
            AddDefinition("LABEL", label.Id, label.Name, label.Owner, label.OwningSchema);
        }
        if (surface is GqlCatalogSurface.Indexes or GqlCatalogSurface.RelationshipTypes or GqlCatalogSurface.PropertyKeys or GqlCatalogSurface.Constraints or GqlCatalogSurface.ObjectOwnership)
        {
            foreach (var type in catalog.GetRelationshipTypes(snapshot))
            {
                token.ThrowIfCancellationRequested();
                if (surface == GqlCatalogSurface.RelationshipTypes) { rows.Add([name, type.Id, type.Name]); }
                AddDefinition("RELATIONSHIP TYPE", type.Id, type.Name, type.Owner, type.OwningSchema);
            }
        }
        return new GraphQueryResult(columns, rows);

        void AddDefinition(string kind, Guid id, string definition, DatabaseObjectOwner owner, string? schema)
        {
            if (surface == GqlCatalogSurface.ObjectOwnership) { Ownership(kind, id, definition, kind, definition, owner, schema); }
            if (surface == GqlCatalogSurface.Indexes)
            {
                foreach (var index in catalog.GetIndexes(id, snapshot))
                {
                    token.ThrowIfCancellationRequested();
                    string method = index.Kind.ToString().ToUpperInvariant();
                    string element = index.ElementKind.ToString().ToUpperInvariant();
                    foreach (var key in index.Properties)
                    { rows.Add([name, id, definition, index.Name, key, false, method, element, index.Analyzer,
                        index.Dimension, index.Similarity?.ToString().ToLowerInvariant()]); }
                }
            }
            if (surface == GqlCatalogSurface.Constraints)
            {
                foreach (var constraint in catalog.GetConstraints(id, snapshot))
                { token.ThrowIfCancellationRequested(); rows.Add([name, kind, id, definition, constraint.Name, constraint.PropertyKey, constraint.Type?.ToString(), constraint.Type is null]); }
            }
            if (surface is not (GqlCatalogSurface.PropertyKeys or GqlCatalogSurface.ObjectOwnership)) { return; }
            var constraints = catalog.GetConstraints(id, snapshot);
            foreach (var property in catalog.GetPropertyKeys(id, snapshot))
            {
                token.ThrowIfCancellationRequested();
                if (surface == GqlCatalogSurface.PropertyKeys)
                {
                    DatabaseType? type = null;
                    bool required = false;
                    foreach (var rule in constraints)
                    {
                        if (rule.PropertyKey != property.Name) { continue; }
                        if (rule.Type is { } scalar) { type = scalar; }
                        else { required = true; }
                    }
                    rows.Add([name, kind, id, definition, property.Name, type?.ToString(), required]);
                }
                else { Ownership(kind, id, definition, "PROPERTY KEY", property.Name, owner, schema); }
            }
            if (surface == GqlCatalogSurface.ObjectOwnership)
            {
                foreach (var constraint in constraints)
                {
                    token.ThrowIfCancellationRequested();
                    Ownership(kind, id, definition, "CONSTRAINT", constraint.Name, owner, schema);
                }
                foreach (var index in catalog.GetIndexes(id, snapshot))
                {
                    token.ThrowIfCancellationRequested();
                    Ownership(kind, id, definition, "INDEX", index.Name, owner, schema);
                }
            }
        }

        void Ownership(string kind, Guid id, string definition, string objectType, string objectName,
            DatabaseObjectOwner owner, string? schema)
            => rows.Add([name, kind, id, definition, objectType, objectName,
                owner == DatabaseObjectOwner.Schema ? "Schema" : "Adhoc", schema]);
    }

    private static DatabaseColumn[] Columns(GqlCatalogSurface surface)
    {
        (string Name, DatabaseType Type)[] definitions = surface switch
        {
            GqlCatalogSurface.Labels =>
                [("DATABASE_NAME", DatabaseType.String), ("LABEL_ID", DatabaseType.Guid), ("LABEL_NAME", DatabaseType.String)],
            GqlCatalogSurface.RelationshipTypes =>
                [("DATABASE_NAME", DatabaseType.String), ("RELATIONSHIP_TYPE_ID", DatabaseType.Guid), ("RELATIONSHIP_TYPE_NAME", DatabaseType.String)],
            GqlCatalogSurface.PropertyKeys =>
                [("DATABASE_NAME", DatabaseType.String), ("DEFINITION_TYPE", DatabaseType.String), ("DEFINITION_ID", DatabaseType.Guid),
                 ("DEFINITION_NAME", DatabaseType.String), ("PROPERTY_KEY", DatabaseType.String), ("DATA_TYPE", DatabaseType.String), ("IS_REQUIRED", DatabaseType.Boolean)],
            GqlCatalogSurface.Indexes =>
                [("DATABASE_NAME", DatabaseType.String), ("LABEL_ID", DatabaseType.Guid), ("LABEL_NAME", DatabaseType.String),
                 ("INDEX_NAME", DatabaseType.String), ("PROPERTY_KEY", DatabaseType.String), ("IS_UNIQUE", DatabaseType.Boolean),
                 ("INDEX_KIND", DatabaseType.String), ("ELEMENT_KIND", DatabaseType.String), ("ANALYZER", DatabaseType.String),
                 ("DIMENSION", DatabaseType.Int32), ("SIMILARITY", DatabaseType.String)],
            GqlCatalogSurface.Constraints =>
                [("DATABASE_NAME", DatabaseType.String), ("DEFINITION_TYPE", DatabaseType.String), ("DEFINITION_ID", DatabaseType.Guid),
                 ("DEFINITION_NAME", DatabaseType.String), ("CONSTRAINT_NAME", DatabaseType.String), ("PROPERTY_KEY", DatabaseType.String),
                 ("DATA_TYPE", DatabaseType.String), ("IS_REQUIRED", DatabaseType.Boolean)],
            GqlCatalogSurface.CurrentGraphType =>
                [("DATABASE_NAME", DatabaseType.String), ("MODE", DatabaseType.String), ("DEFINITION", DatabaseType.String)],
            GqlCatalogSurface.ObjectOwnership =>
                [("DATABASE_NAME", DatabaseType.String), ("DEFINITION_TYPE", DatabaseType.String), ("DEFINITION_ID", DatabaseType.Guid),
                 ("DEFINITION_NAME", DatabaseType.String), ("OBJECT_TYPE", DatabaseType.String), ("OBJECT_NAME", DatabaseType.String),
                 ("OWNER", DatabaseType.String), ("OWNING_SCHEMA", DatabaseType.String)],
            _ => throw new GraphPlanningException("CG05001", ErrorMessages.IntrospectionColumnsGraphPlanning),
        };
        var columns = new DatabaseColumn[definitions.Length];
        for (int ordinal = 0; ordinal < definitions.Length; ordinal++)
        {
            columns[ordinal] = new DatabaseColumn
            {
                Name = definitions[ordinal].Name,
                Type = definitions[ordinal].Type,
                Ordinal = ordinal,
                IsNullable = definitions[ordinal].Name is "DATA_TYPE" or "OWNING_SCHEMA" or "ANALYZER" or "DIMENSION" or "SIMILARITY",
            };
        }
        return columns;
    }
}

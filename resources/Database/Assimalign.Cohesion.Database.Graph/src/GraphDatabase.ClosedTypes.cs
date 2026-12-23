using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph;

public sealed partial class GraphDatabase
{
    // Typed callers can supply mutable collections and a comparer different from storage's.
    // Validate and encode the same private, ordinal copy. Graph scalar values are immutable.
    private static IReadOnlyDictionary<string, object?>? CopyClosedProperties(GraphOperation operation, IReadOnlyDictionary<string, object?>? properties)
    {
        if (properties is null) { return null; }
        operation.EnsureQueryBudget();
        operation.Updates.Charge(128L + 96L * properties.Count);
        return new Dictionary<string, object?>(properties, StringComparer.Ordinal);
    }

    private void ValidateClosedNodeWrite(GraphOperation operation, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties, bool deferRequired, CancellationToken token)
    {
        var budget = operation.EnsureQueryBudget();
        using var memory = new GraphMemoryOwner(budget.Memory);
        var snapshot = operation.Context.Snapshot;
        var latest = LatestSnapshot(operation.Context);
        budget.Consume();
        Catalog.CheckClosedMarker(snapshot, latest, memory.Add);
        memory.Add(128L + 16L * labels.Count);
        var matching = new List<GraphNodeTypeDeclaration>(labels.Count);
        foreach (string label in labels)
        {
            token.ThrowIfCancellationRequested();
            budget.Consume();
            var metadata = Catalog.FindLabel(label, snapshot);
            if (metadata != Catalog.FindLabel(label, latest)) { DatabaseTransactionAbortedException.ThrowGraphConflict(); }
            if (metadata is null) { throw ClosedViolation(ErrorMessages.ClosedLabelToken, label); }
            var nodeType = Catalog.GetNodeTypeForWrite(label, snapshot, latest, memory.Add);
            if (nodeType is not null)
            {
                matching.Add(nodeType);
                ValidateNodeType(nodeType, labels, properties, deferRequired, existingData: false);
            }
            ValidateIndependentProperties(metadata.Value.Id, label, properties, operation, deferRequired);
        }
        CheckPropertyTokens(operation, properties, token);
        ValidateClosedNode(matching, labels, properties, deferRequired);
    }

    // MERGE can acquire an identifying label through ON CREATE. Every provisional token must
    // already exist, but membership and the union of allowed names depend on the final labels.
    internal static void ValidateClosedNode(IReadOnlyList<GraphNodeTypeDeclaration> matching, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties, bool deferRequired)
    {
        if (deferRequired) { return; }
        if (matching.Count == 0) { throw ClosedViolation(ErrorMessages.ClosedNodeMembership, string.Join(", ", labels)); }
        for (int i = 0; i < labels.Count; i++)
        {
            string label = labels[i];
            if (!DeclaresLabel(matching, label)) { throw ClosedViolation(ErrorMessages.ClosedNodeLabel, label); }
        }
        if (properties is null) { return; }
        foreach (string key in properties.Keys)
        {
            bool declared = false;
            for (int i = 0; i < matching.Count; i++)
            {
                if (DeclaresProperty(matching[i].Properties, key)) { declared = true; break; }
            }
            if (!declared) { throw ClosedViolation(ErrorMessages.ClosedNodeProperty, key); }
        }
    }

    private static bool DeclaresLabel(IReadOnlyList<GraphNodeTypeDeclaration> matching, string label)
    {
        for (int i = 0; i < matching.Count; i++)
        {
            var type = matching[i];
            if (type.IdentifyingLabel == label) { return true; }
            for (int j = 0; j < type.ImpliedLabels.Count; j++)
            {
                if (type.ImpliedLabels[j] == label) { return true; }
            }
        }
        return false;
    }

    private static bool DeclaresProperty(IReadOnlyList<GraphPropertyTypeDeclaration> properties, string key)
    {
        for (int i = 0; i < properties.Count; i++)
        {
            if (properties[i].Name == key) { return true; }
        }
        return false;
    }

    private Guid ValidateClosedEdgeWrite(GraphOperation operation, string type, IReadOnlyDictionary<string, object?>? properties,
        bool deferRequired, IReadOnlyList<string>? sourceLabels, IReadOnlyList<string>? targetLabels, CancellationToken token,
        out GraphEdgeTypeDeclaration? edgeType, GraphNodeId? from = null, GraphNodeId? to = null)
    {
        var budget = operation.EnsureQueryBudget();
        using var memory = new GraphMemoryOwner(budget.Memory);
        var snapshot = operation.Context.Snapshot;
        var latest = LatestSnapshot(operation.Context);
        budget.Consume();
        Catalog.CheckClosedMarker(snapshot, latest, memory.Add);
        budget.Consume();
        edgeType = Catalog.GetEdgeTypeForWrite(type, snapshot, latest, memory.Add);
        var metadata = Catalog.FindRelationshipType(type, snapshot);
        if (metadata != Catalog.FindRelationshipType(type, latest)) { DatabaseTransactionAbortedException.ThrowGraphConflict(); }
        if (metadata is null) { throw ClosedViolation(ErrorMessages.ClosedRelationshipToken, type); }
        if (edgeType is not null)
        {
            if (from is { } sourceId && to is { } targetId)
            {
                var source = Store.FindNode(sourceId.Value, latest);
                var target = sourceId == targetId ? source : Store.FindNode(targetId.Value, latest);
                sourceLabels = source?.Labels;
                targetLabels = target?.Labels;
            }
            if (sourceLabels is not null && targetLabels is not null)
            { ValidateEdgeType(edgeType, sourceLabels, targetLabels, properties, deferRequired, false); }
            else { ValidateEdgeProperties(edgeType, properties, deferRequired); }
        }
        CheckPropertyTokens(operation, properties, token);
        ValidateClosedEdge(type, edgeType, deferRequired ? null : properties);
        ValidateIndependentProperties(metadata.Value.Id, type, properties, operation, deferRequired);
        return metadata.Value.Id;
    }

    internal static void ValidateClosedEdge(string type, GraphEdgeTypeDeclaration? edgeType, IReadOnlyDictionary<string, object?>? properties)
    {
        if (edgeType is null) { throw ClosedViolation(ErrorMessages.ClosedRelationshipType, type); }
        if (properties is null) { return; }
        foreach (string key in properties.Keys)
        {
            if (!DeclaresProperty(edgeType.Properties, key))
            { throw ClosedViolation(ErrorMessages.ClosedRelationshipProperty, type, key); }
        }
    }

    // A property name is a database-wide token. Closed writes enforce all owner metadata and
    // reuse that token, including on a second label which has no per-owner kind-3 record.
    private void CheckPropertyTokens(GraphOperation operation, IReadOnlyDictionary<string, object?>? properties, CancellationToken token)
    {
        if (properties is null) { return; }
        foreach (string key in properties.Keys)
        {
            token.ThrowIfCancellationRequested();
            operation.QueryBudget!.Consume();
            if (!Catalog.HasPropertyKey(key, operation.Context.Snapshot)) { throw ClosedViolation(ErrorMessages.ClosedPropertyToken, key); }
        }
    }

    private static DatabaseException ClosedViolation(string format, params object?[] names)
        => DatabaseException.CreateGraphFailure("CG03014", string.Format(CultureInfo.CurrentCulture, format, names));
}

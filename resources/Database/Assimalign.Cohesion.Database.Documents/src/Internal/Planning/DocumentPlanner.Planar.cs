using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    private static DocumentIndexMetadata? PlanarIndex(OqlCallExpression call, string? alias,
        IReadOnlyList<DocumentIndexMetadata> indexes, out string reason)
    {
        if (call.Arguments[0] is not OqlPathExpression path || IndexPath(path, alias) is not string key)
        { reason = "collection_path_required"; return null; }
        if (!DocumentPlanarShape.FixedArguments(call))
        { reason = "literal_or_parameter_required"; return null; }
        reason = "no_planar_index";
        foreach (var index in indexes)
        {
            if (index.Planar.HasValue && index.Path == key) { return index; }
        }
        return null;
    }

    // Recurse only through AND. Avoid allocating an iterator or collecting
    // predicates on every ordinary scalar plan.
    private static DocumentPlanarRangePath? PlanarRange(OqlExpression? expression, string? alias,
        IReadOnlyList<DocumentIndexMetadata> indexes, ref string? reason)
    {
        if (expression is OqlBinaryExpression { Operator: "AND" } and)
        {
            return PlanarRange(and.Left, alias, indexes, ref reason) ??
                PlanarRange(and.Right, alias, indexes, ref reason);
        }
        if (expression is OqlCallExpression call && DocumentPlanarShape.IsPredicate(call.Name))
        {
            if (PlanarIndex(call, alias, indexes, out var failure) is { } index)
            { return new DocumentPlanarRangePath(index, call); }
            reason = failure;
        }
        return null;
    }

    private static bool ContainsPlanar(OqlExpression? expression)
    {
        if (expression is null) { return false; }
        if (expression is OqlCallExpression call && DocumentPlanarShape.IsFunction(call.Name)) { return true; }
        foreach (var child in NestedChildren(expression)) { if (ContainsPlanar(child)) { return true; } }
        return false;
    }

    private DocumentAccessPath PlanarNearest(DocumentLogicalPlan logical, OqlCallExpression call, int position,
        IReadOnlyList<DocumentIndexMetadata> indexes, DocumentAccessPath input, bool nested)
    {
        var query = logical.Query;
        if (position != 0) { return Exact("preceding_sort_key"); }
        if (query.OrderBy.Count != 1) { return Exact("additional_sort_key"); }
        if (query.OrderBy[0].Descending) { return Exact("descending"); }
        if (logical.Limit is not long limit) { return Exact("limit_required"); }
        if (limit > DocumentPlanarNearestPath.MaxCount || logical.Offset > DocumentPlanarNearestPath.MaxCount - limit)
        { return Exact("limit_plus_offset_exceeds_4096"); }
        if (logical.IsGrouped || HasWindows(query) || query.IsDistinct || query.Bindings.Count != 0 || nested || HasSubquery(query, _cancellationToken))
        { return Exact("requires_complete_input"); }
        if (PlanarIndex(call, DocumentSourceName.Of(query), indexes, out string reason) is not { } index)
        { return Exact(reason); }
        var evaluator = new DocumentExpressionEvaluator(null, _parameters, _cancellationToken);
        var point = evaluator.PlanarShape(call).Geometry.Coordinates[0];
        var options = index.Planar!.Value;
        if (point.X < options.Min || point.Y < options.Min || point.X > options.Max || point.Y > options.Max)
        { return Exact("origin_outside_grid"); }
        return new DocumentPlanarNearestPath(index, call, (int)(limit + logical.Offset),
            logical.Projections.Any(DocumentPlanarNearestPath.NeedsInference));

        DocumentAccessPath Exact(string why) => _estimateSinglePath ? new DocumentExactPlanarPath(input, why) : input;
    }
}

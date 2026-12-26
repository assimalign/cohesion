using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    private static DocumentIndexMetadata? SpatialIndex(OqlCallExpression call, string? alias,
        IReadOnlyList<DocumentIndexMetadata> indexes, IReadOnlySet<string>? variables, out string reason)
    {
        if (call.Arguments[0] is not OqlPathExpression path || IsVariablePath(path, variables) || IndexPath(path, alias) is not string key)
        { reason = "collection_path_required"; return null; }
        bool geo = DocumentGeoShape.IsFunction(call.Name);
        if (!(geo ? DocumentGeoShape.FixedArguments(call) : DocumentPlanarShape.FixedArguments(call)))
        { reason = "literal_or_parameter_required"; return null; }
        reason = geo ? "no_geo_index" : "no_planar_index";
        foreach (var index in indexes)
        {
            if ((geo ? index.IsGeo : index.Planar.HasValue) && index.Path == key) { return index; }
        }
        return null;
    }

    // Recurse only through AND. Avoid allocating an iterator or collecting
    // predicates on every ordinary scalar plan.
    private static DocumentSpatialRangePath? SpatialRange(OqlExpression? expression, string? alias,
        IReadOnlyList<DocumentIndexMetadata> indexes, IReadOnlySet<string>? variables, ref string? reason)
    {
        if (expression is OqlBinaryExpression { Operator: "AND" } and)
        {
            return SpatialRange(and.Left, alias, indexes, variables, ref reason) ??
                SpatialRange(and.Right, alias, indexes, variables, ref reason);
        }
        if (expression is OqlCallExpression call && (DocumentPlanarShape.IsPredicate(call.Name) || DocumentGeoShape.IsPredicate(call.Name)))
        {
            if (SpatialIndex(call, alias, indexes, variables, out var failure) is { } index)
            { return new DocumentSpatialRangePath(index, call); }
            reason = failure;
        }
        return null;
    }

    private static bool ContainsSpatial(OqlExpression? expression, bool geo)
    {
        if (expression is null || geo && expression is OqlSubqueryExpression) { return false; }
        if (expression is OqlCallExpression call && (geo ? DocumentGeoShape.IsFunction(call.Name) : DocumentPlanarShape.IsFunction(call.Name))) { return true; }
        foreach (var child in NestedChildren(expression)) { if (ContainsSpatial(child, geo)) { return true; } }
        return false;
    }

    private DocumentAccessPath SpatialNearest(DocumentLogicalPlan logical, OqlCallExpression call, int position,
        IReadOnlyList<DocumentIndexMetadata> indexes, DocumentAccessPath input, IReadOnlySet<string>? variables, DocumentOperation? operation)
    {
        var query = logical.Query;
        bool geo = call.Name == "GEO_DISTANCE";
        if (position != 0) { return Exact("preceding_sort_key"); }
        if (query.OrderBy.Count != 1) { return Exact("additional_sort_key"); }
        if (query.OrderBy[0].Descending) { return Exact("descending"); }
        if (logical.Limit is not long limit) { return Exact("limit_required"); }
        if (limit > DocumentSpatialNearestPath.MaxCount || logical.Offset > DocumentSpatialNearestPath.MaxCount - limit)
        { return Exact("limit_plus_offset_exceeds_4096"); }
        if (logical.IsGrouped || HasWindows(query) || query.IsDistinct || query.Bindings.Count != 0)
        { return Exact("requires_complete_input"); }
        if (SpatialIndex(call, DocumentSourceName.Of(query), indexes, variables, out string reason) is not { } index)
        { return Exact(reason); }
        var evaluator = new DocumentExpressionEvaluator(null, _parameters, _cancellationToken, operation: operation);
        if (geo)
        {
            if (evaluator.GeoShape(call).Geography.Geometry is not { Kind: DatabaseGeometryKind.Point, IsEmpty: false })
            { return Exact("nonempty_point_required"); }
        }
        else
        {
            var point = evaluator.PlanarShape(call).Geometry.Coordinates[0];
            var options = index.Planar!.Value;
            if (point.X < options.Min || point.Y < options.Min || point.X > options.Max || point.Y > options.Max)
            { return Exact("origin_outside_grid"); }
        }
        var others = WithoutOrder(input);
        if (IsFew(ref others, index.CollectionId, limit + logical.Offset, out long reads)) { return Exact("few_documents"); }
        return new DocumentSpatialNearestPath(index, call, (int)(limit + logical.Offset), others, reads) { IdentityRange = input.IdentityRange };

        DocumentAccessPath Exact(string why) => _estimateSinglePath ? new DocumentExactSpatialPath(input, why) { Geo = geo } : input;
    }
}

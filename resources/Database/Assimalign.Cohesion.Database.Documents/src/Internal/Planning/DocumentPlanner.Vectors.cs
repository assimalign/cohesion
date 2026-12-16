using System.Collections.Generic;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    private DocumentAccessPath VectorAccess(DocumentLogicalPlan logical, OqlCallExpression call, int position,
        IReadOnlyList<DocumentIndexMetadata> indexes, DocumentAccessPath input, bool nested)
    {
        var query = logical.Query;
        if (position != 0) { return Exact("preceding_sort_key"); }
        if (call.Name is "VECTOR_DISTANCE" or "KNN_DISTANCE") { return Exact("exact_function"); }
        if (query.OrderBy[0].Descending) { return Exact("descending"); }
        if (logical.Limit is not long limit) { return Exact("limit_required"); }
        if (limit > 4096 || logical.Offset > 4096 - limit) { return Exact("limit_plus_offset_exceeds_4096"); }
        if (logical.IsGrouped || HasWindows(query) || query.IsDistinct || query.Bindings.Count != 0 || nested || HasSubquery(query, _cancellationToken))
        { return Exact("requires_complete_input"); }
        string alias = DocumentSourceName.Of(query);
        if (call.Arguments[0] is not OqlPathExpression { Segments.Count: > 1 } path || path.Segments[0].Name != alias)
        { return Exact("collection_path_required"); }
        if (call.Arguments[2] is not OqlLiteralExpression { Value: string name }) { return Exact("literal_metric_required"); }
        var similarity = DocumentVectors.Similarity(name);
        var operand = call.Arguments[1];
        int dimension;
        if (operand is OqlArrayExpression array)
        {
            foreach (var item in array.Elements)
            {
                if (item is not (OqlLiteralExpression or OqlUnaryExpression { Operator: "+" or "-", Operand: OqlLiteralExpression }))
                { return Exact("literal_or_parameter_required"); }
            }
            dimension = array.Elements.Count;
        }
        else if (operand is OqlParameterExpression parameter)
        {
            var evaluator = new DocumentExpressionEvaluator(null, _parameters, _cancellationToken);
            if (evaluator.VectorOperand(parameter, default, null) is not JsonElement { ValueKind: JsonValueKind.Array } json)
            { return Exact("invalid_query_vector"); }
            dimension = json.GetArrayLength();
        }
        else { return Exact("literal_or_parameter_required"); }

        string? key = IndexPath(path, alias);
        bool samePath = false, sameMetric = false;
        foreach (var index in indexes)
        {
            if (index.Dimension == 0 || index.Path != key) { continue; }
            samePath = true;
            if (index.Similarity != similarity) { continue; }
            sameMetric = true;
            if (index.Dimension != dimension) { continue; }
            return new DocumentVectorPath(index, operand, (int)(limit + logical.Offset), query.Predicate is not null);
        }
        return Exact(sameMetric ? "dimension_mismatch" : samePath ? "metric_mismatch" : "no_vector_index");

        DocumentAccessPath Exact(string reason) => _estimateSinglePath ? new DocumentExactDistancePath(input, reason) : input;
    }
}

using System;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphVectors
{
    internal static VectorMetric Metric(GraphIndexMetadata index)
        => index.Similarity == GraphVectorSimilarity.Cosine ? VectorMetric.Cosine : VectorMetric.L2;

    private static bool Rankable(DatabaseVector vector, GraphIndexMetadata index)
        => vector.Dimension == index.Dimension &&
            (index.Similarity != GraphVectorSimilarity.Cosine || vector.Components.ContainsAnyExcept(0f));

    internal static DatabaseVector? Member(GraphIndexMetadata index, GraphRecord record)
    {
        if (index.ElementKind == GraphIndexElementKind.Node
            ? record.LabelIds is null || !record.LabelIds.Contains(index.DefinitionIds[0])
            : record.Relationship is null || record.TypeId != index.DefinitionIds[0]) { return null; }
        var properties = record.Node?.Properties ?? record.Relationship!.Value.Properties;
        return properties.TryGetValue(index.Properties[0], out var value) &&
            value is DatabaseVector vector && Rankable(vector, index) ? vector : null;
    }

    internal static DatabaseVector Query(object value, GraphIndexMetadata index, GraphEvaluationContext context)
    {
        var vector = value switch
        {
            DatabaseVector direct => direct,
            object?[] list => GraphExpressionEvaluator.Vector(list, context),
            _ => null,
        };
        return vector is not null && Rankable(vector, index) ? vector
            : throw new GraphPlanningException("CG02013", ErrorMessages.VectorQueryInvalid);
    }

    internal static double Score(VectorMetric metric, DatabaseVector left, DatabaseVector right)
    {
        if (left.Dimension != right.Dimension)
        { throw new GraphPlanningException("CG02013", ErrorMessages.VectorSimilarityInvalid); }
        double distance = VectorDistance.Measure(metric, left, right);
        if (!double.IsFinite(distance))
        { throw new GraphPlanningException("CG02013", ErrorMessages.VectorSimilarityInvalid); }
        return Score(metric, distance);
    }

    internal static double Score(VectorMetric metric, double distance)
        => metric == VectorMetric.Cosine ? 1d - distance / 2d : 1d / (1d + distance * distance);
}

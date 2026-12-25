using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentVectors
{
    internal static bool IsDistance(string name) =>
        name is "APPROX_VECTOR_DISTANCE" or "ANN_DISTANCE" or "VECTOR_DISTANCE" or "KNN_DISTANCE";

    internal static DocumentSimilarity Similarity(string? name) => name?.ToUpperInvariant() switch
    {
        "COSINE" => DocumentSimilarity.Cosine,
        "DOT" => DocumentSimilarity.Dot,
        "L2" or "EUCLIDEAN" => DocumentSimilarity.L2,
        "L2_SQUARED" or "EUCLIDEAN_SQUARED" => DocumentSimilarity.L2Squared,
        _ => throw new DocumentPlanningException("CD02029", ErrorMessages.VectorMetricInvalid)
    };

    internal static decimal? Distance(object? left, object? right, object? metric, CancellationToken token)
    {
        var similarity = Similarity(metric as string);
        var vector = DocumentVectorValue.Read(left, similarity, token);
        if (vector is null || DocumentVectorValue.Read(right, similarity, token, vector.Dimension) is not { } query) { return null; }
        double distance = VectorDistance.Measure(DocumentVectorValue.Metric(similarity), vector, query);
        return ApproximateNumber.ToDecimal(similarity == DocumentSimilarity.L2Squared ? distance * distance : distance);
    }
}

using System;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Persist the SQL++ distinction between L2 and L2_SQUARED even though they
// share a graph ordering. These are catalog tags, not VectorMetric ordinals.
internal enum DocumentSimilarity : byte
{
    None = 0,
    Cosine = 1,
    Dot = 2,
    L2 = 3,
    L2Squared = 4
}

internal static class DocumentVectorValue
{
    internal static string? Name(DocumentSimilarity similarity) => similarity switch
    {
        DocumentSimilarity.Cosine => "COSINE",
        DocumentSimilarity.Dot => "DOT",
        DocumentSimilarity.L2 => "L2",
        DocumentSimilarity.L2Squared => "L2_SQUARED",
        _ => null
    };

    internal static VectorMetric Metric(DocumentSimilarity similarity) => similarity switch
    {
        DocumentSimilarity.Dot => VectorMetric.InnerProduct,
        DocumentSimilarity.Cosine => VectorMetric.Cosine,
        DocumentSimilarity.L2 or DocumentSimilarity.L2Squared => VectorMetric.L2,
        _ => throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid)
    };

    internal static DatabaseVector? Read(object? value, DocumentSimilarity similarity, CancellationToken token, int dimension = 0)
    {
        if (value is not JsonElement { ValueKind: JsonValueKind.Array } array) { return null; }
        int count = array.GetArrayLength();
        if (count is < 1 or > 16_000 || dimension != 0 && count != dimension) { return null; }
        Span<float> coordinates = count <= 256 ? stackalloc float[count] : new float[count];
        bool nonzero = false;
        int i = 0;
        foreach (var component in array.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (component.ValueKind != JsonValueKind.Number || !component.TryGetDecimal(out decimal number)) { return null; }
            float coordinate = (float)number;
            if (!float.IsFinite(coordinate)) { return null; }
            nonzero |= coordinate != 0;
            coordinates[i++] = coordinate;
        }
        // An undefined cosine has no finite OQL value. Keep those documents
        // with the other NULL distances, including when the query is zero.
        return !nonzero && similarity == DocumentSimilarity.Cosine ? null : DatabaseVector.Create(coordinates);
    }
}

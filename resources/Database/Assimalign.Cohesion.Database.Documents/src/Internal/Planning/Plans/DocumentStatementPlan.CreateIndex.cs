using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentCreateIndexPlan(DocumentCollectionMetadata Collection, string IndexName, IReadOnlyList<DocumentIndexKey> Keys, bool IsUnique, bool IfNotExists, bool IncludeMissing = false, byte AnalyzerId = 0,
    ushort Dimension = 0, DocumentSimilarity Similarity = default, DocumentSpatialIndexOptions? Spatial = null) : DocumentStatementPlan;

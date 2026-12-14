using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed record DocumentFieldSamplePlan : DocumentSystemCollectionPlan
{
    internal DocumentFieldSamplePlan(DocumentLogicalPlan logical, SortedSet<string>? collectionFilter)
        : base(logical, DocumentSystemCollections.Fields)
    {
        CollectionFilter = collectionFilter;
    }

    internal SortedSet<string>? CollectionFilter { get; }
}

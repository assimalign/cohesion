using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Canonical SQL with the resolved function identities in expression preorder.</summary>
internal sealed record SqlStoredGeneration(string Text, IReadOnlyList<string> Calls, bool IsVirtual = false)
{
    // Binding only. A joined scope can contain several copies of the same source
    // with different offsets. Each table version supplies its own live ordinals.
    internal SqlCatalogTable? Source { get; init; }
    internal int Ordinal { get; init; }
}

using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>A durable property-graph node.</summary>
/// <param name="Id">Stable nonzero identity.</param><param name="Labels">Ordinal labels.</param><param name="Properties">Scalar properties.</param>
internal readonly record struct StoredGraphNode(ulong Id, IReadOnlyList<string> Labels, IReadOnlyDictionary<string, object?> Properties);

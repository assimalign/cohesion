using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Nodes have stable nonzero identities, ordinal labels and scalar properties.
/// </summary>
internal readonly record struct StoredGraphNode(ulong Id, IReadOnlyList<string> Labels, IReadOnlyDictionary<string, object?> Properties);

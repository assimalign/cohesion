using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Relationships have stable nonzero identities and directed endpoints.
/// </summary>
internal readonly record struct StoredGraphRelationship(ulong Id, ulong SourceId, ulong TargetId, string Type, IReadOnlyDictionary<string, object?> Properties);

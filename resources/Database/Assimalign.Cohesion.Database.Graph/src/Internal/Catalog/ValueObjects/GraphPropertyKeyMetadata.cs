using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A key known to a label or relationship type, independently of its constraints.
/// </summary>
internal readonly record struct GraphPropertyKeyMetadata(Guid DefinitionId, string Name);

using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A relationship-type definition.
/// </summary>
internal readonly record struct GraphRelationshipTypeMetadata(Guid Id, string Name);

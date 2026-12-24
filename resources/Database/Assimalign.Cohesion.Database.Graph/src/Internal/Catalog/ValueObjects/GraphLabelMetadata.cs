using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A node-label definition.
/// </summary>
internal readonly record struct GraphLabelMetadata(Guid Id, string Name);

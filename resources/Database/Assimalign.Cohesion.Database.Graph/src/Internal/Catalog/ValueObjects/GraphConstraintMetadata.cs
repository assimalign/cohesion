using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A named single-property type or existence constraint on a label or relationship type.
/// </summary>
/// <remarks>A type constraint permits absent and null values. An existence constraint requires a non-null value.</remarks>
internal readonly record struct GraphConstraintMetadata(Guid DefinitionId, string Name, string PropertyKey, DatabaseType? Type = null);

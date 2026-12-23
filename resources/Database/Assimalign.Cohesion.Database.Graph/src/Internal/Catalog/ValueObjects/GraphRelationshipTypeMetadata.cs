using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A relationship-type definition and the authority that owns it.
/// </summary>
internal readonly record struct GraphRelationshipTypeMetadata(Guid Id, string Name,
    DatabaseObjectOwner Owner = DatabaseObjectOwner.Adhoc, string? OwningSchema = null);

using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A node-label definition and the authority that owns it.
/// </summary>
internal readonly record struct GraphLabelMetadata(Guid Id, string Name,
    DatabaseObjectOwner Owner = DatabaseObjectOwner.Adhoc, string? OwningSchema = null);

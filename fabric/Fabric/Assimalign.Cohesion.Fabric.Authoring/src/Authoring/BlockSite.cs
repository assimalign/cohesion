using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Identifies where a platform block is attached to a resource declaration.
/// </summary>
/// <param name="Platform">The platform that owns the block.</param>
/// <param name="Predefined">The defaults for the resource or tier, if any.</param>
/// <param name="Where">The text identifying the location of the block.</param>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record BlockSite(Platform Platform, Predefined? Predefined, string Where);

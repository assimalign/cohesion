using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies the location and declaration data for a platform's options.
/// </summary>
/// <param name="Platform">The target that owns the options.</param>
/// <param name="Data">The declaration-specific data for the options, if any.</param>
/// <param name="Where">The text identifying the location of the options.</param>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: the declaration contract uses a concrete record for this value.
public sealed record PlatformOptionsContext(FabricApplicationTarget Platform,
    [property: EditorBrowsable(EditorBrowsableState.Never)] object? Data, string Where);

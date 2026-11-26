using System;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Seals values as provider and platform packages attach them to declarations.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: declaration setters use a static helper to seal typed maps.
public static class Sealed
{
    /// <summary>
    /// Validates and seals a map assigned to a declaration member.
    /// </summary>
    /// <typeparam name="TMap">The type of the declaration map.</typeparam>
    /// <param name="map">The map being assigned.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The sealed map.</returns>
    /// <exception cref="ArgumentException">The map is null.</exception>
    public static TMap Map<TMap>(TMap? map, string member) where TMap : SealableMap
    {
        var known = Declared.NotNull(map, member);
        known.MakeReadOnly(member);
        return known;
    }
}

using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the sealing mechanism shared by declaration maps.
/// </summary>
public abstract class DeclarationMap
{
    private protected string? SealedAs { get; private set; }

    /// <summary>
    /// Seals the map under the specified declaration member name.
    /// </summary>
    /// <param name="member">The name of the declaration member.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void MakeReadOnly(string member) => SealedAs ??= member;

    /// <summary>
    /// Freezes the supplied map under the declaration member name.
    /// </summary>
    /// <typeparam name="TMap">The type of the declaration map.</typeparam>
    /// <param name="map">The map being assigned.</param>
    /// <param name="member">The name of the declaration member.</param>
    /// <returns>The frozen map.</returns>
    /// <exception cref="FabricDeclarationException">The map is null.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static TMap Freeze<TMap>(TMap? map, string member) where TMap : DeclarationMap
    {
        var known = FabricDeclarationException.ThrowIfNullDeclarationMember(map, member);
        known.MakeReadOnly(member);
        return known;
    }
}

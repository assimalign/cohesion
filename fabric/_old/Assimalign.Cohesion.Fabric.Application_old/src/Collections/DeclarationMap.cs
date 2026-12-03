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
    internal void MakeReadOnly(string member) => SealedAs ??= member;
}

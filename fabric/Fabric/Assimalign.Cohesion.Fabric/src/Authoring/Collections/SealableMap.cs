using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides the sealing mechanism for maps attached to declarations.
/// </summary>
public abstract class SealableMap
{
    private protected string? SealedAs { get; private set; }

    /// <summary>
    /// Seals the map under the specified declaration member name.
    /// </summary>
    /// <param name="member">The name of the declaration member.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void MakeReadOnly(string member) => SealedAs ??= member;
}

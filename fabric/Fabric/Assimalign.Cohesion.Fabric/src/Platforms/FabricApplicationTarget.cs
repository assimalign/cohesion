using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies a platform registered by a platform package.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record FabricApplicationTarget
{
    private FabricApplicationTarget(string name, string word)
    {
        Name = name;
        Word = word;
    }

    /// <summary>
    /// Gets the platform identifier.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the identifier as it appears in AppHost code.
    /// </summary>
    /// <remarks>For platform packages formatting authoring diagnostics.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Word { get; }

    /// <summary>
    /// Registers a platform identity and its AppHost member name.
    /// </summary>
    /// <param name="name">The name to use.</param>
    /// <param name="word">The member name exposed by the platform package.</param>
    /// <returns>The defined platform or catalog member.</returns>
    /// <remarks>For platform packages that publish a member on <see cref="Platforms"/>.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static FabricApplicationTarget Define(string name, string word) => new(name, word);

    /// <inheritdoc />
public override string ToString() => Name;
}

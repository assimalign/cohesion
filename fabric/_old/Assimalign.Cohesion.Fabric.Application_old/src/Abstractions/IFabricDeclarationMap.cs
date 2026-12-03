using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Lets providers read and seal a declaration map.</summary>
/// <typeparam name="T">The type of a map entry.</typeparam>
public interface IFabricDeclarationMap<T>
{
    /// <summary>Returns the configured entries in declaration order.</summary>
    /// <returns>The configured entries.</returns>
    IReadOnlyList<KeyValuePair<string, T>> Entries();

    /// <summary>Seals the map under the specified declaration member name.</summary>
    /// <param name="member">The name of the declaration member.</param>
    void Freeze(string member);
}

using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Lets platform packages attach options and providers seal them.</summary>
public interface IFabricPlatformOptionsCollection
{
    /// <summary>
    /// Attaches options for the specified target.
    /// </summary>
    /// <param name="platform">The target associated with the declaration.</param>
    /// <param name="options">The platform options to attach.</param>
    /// <exception cref="FabricDeclarationException">The options are null.</exception>
    /// <exception cref="InvalidOperationException">The target already has options or the collection is sealed.</exception>
    void SetPlatformOptions(FabricApplicationTarget platform, IFabricPlatformOptions options);

    /// <summary>
    /// Prevents additional options from being attached.
    /// </summary>
    /// <param name="because">The reason the options are sealed.</param>
    void SealPlatformOptions(string because);
}

using System;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Declares volumes in the current resource scope.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class StorageSection
{
    private readonly IFabricApplicationResourceCollection _scope;

    internal StorageSection(IFabricApplicationResourceCollection scope)
    {
        _scope = scope;
    }

    /// <summary>Declares a volume.</summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="declaration">The declaration of the resource.</param>
    /// <returns>The declared volume.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    [OverloadResolutionPriority(1)]
    public Volume AddVolume(string name, VolumeDeclaration declaration)
        => new(_scope.Declare(Volume.Type, name, DeclarationCallback.Object(name, declaration)));

    /// <summary>Declares a volume.</summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="size">The volume capacity.</param>
    /// <param name="configure">The callback that configures the resource before it is declared.</param>
    /// <returns>The declared volume.</returns>
    /// <exception cref="ArgumentException">A declaration argument is invalid.</exception>
    /// <exception cref="FabricDeclarationException">The resource name or a shared declaration value is invalid.</exception>
    /// <exception cref="InvalidOperationException">The declaration is refused in this scope.</exception>
    public Volume AddVolume(string name, ByteSize size, Action<VolumeDeclaration>? configure = null)
        => new(_scope.Declare(Volume.Type, name, DeclarationCallback.Run(name, new() { Size = size }, configure)));
}

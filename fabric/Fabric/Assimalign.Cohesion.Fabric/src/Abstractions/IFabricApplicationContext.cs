using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Exposes the identity, targets and services of a built fabric application.</summary>
public interface IFabricApplicationContext
{
    /// <summary>Gets the application name.</summary>
    string Name { get; }

    /// <summary>Gets the fixed list of target platforms.</summary>
    IReadOnlyList<FabricApplicationTarget> TargetPlatforms { get; }

    /// <summary>Gets the built application's service provider.</summary>
    IServiceProvider ServiceProvider { get; }
}

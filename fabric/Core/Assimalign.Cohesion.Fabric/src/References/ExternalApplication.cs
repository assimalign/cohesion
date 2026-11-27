using System;
using System.Collections.Generic;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies another application and the AppHost that supplies it for local runs.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete application handle is the receiver for external resource sections.
public sealed class ExternalApplication
{
    private readonly FabricApplicationResourceCollection _app;
    private readonly List<string> _reads = new();

    internal ExternalApplication(FabricApplicationResourceCollection app, string name, AppHostProject localStandIn)
    {
        this._app = app;
        Name = name;
        LocalStandIn = localStandIn;
    }

    /// <summary>
    /// Gets the name of the application.
    /// </summary>
    public string Name { get; }
    /// <summary>
    /// Gets the project supplying resources for a local run.
    /// </summary>
    public AppHostProject LocalStandIn { get; }
    internal IReadOnlyList<string> Reads => _reads;

    /// <summary>
    /// Records a reference to one of this application’s resources.
    /// </summary>
    /// <param name="type">The resource type identifier.</param>
    /// <param name="name">The name to use.</param>
    /// <returns>The identity of the referenced resource.</returns>
    /// <exception cref="FabricDeclarationException">The resource name is invalid.</exception>
    /// <remarks>For provider and fabric packages implementing a resource lookup.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity Reference(ResourceTypeName type, string name)
    {
        _app.RefuseAfterBuild($"The reference to '{Name}/{type}/{name}'");
        _reads.Add($"{Name}/{type}/{FabricDeclarationException.ThrowIfInvalidName(name, "a resource name")}");
        return new(_app, Name, type, new ResourceName(name), null);
    }
}

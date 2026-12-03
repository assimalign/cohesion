using System;
using System.Collections.Generic;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies another application and the AppHost that supplies it for local runs.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete application handle is the receiver for external resource sections.
public sealed class ExternalApplication : IExternalApplicationResourceCollection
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

    ExternalResourceSection<TResource> IExternalApplicationResourceCollection.CreateExternalResourceSection<TResource>(
        ResourceTypeName type, Func<ResourceIdentity, TResource> create)
        => new(this, type, create);

    ResourceIdentity IExternalApplicationResourceCollection.Reference(ResourceTypeName type, string name)
    {
        _app.RefuseAfterBuild($"The reference to '{Name}/{type}/{name}'");
        _reads.Add($"{Name}/{type}/{FabricDeclarationException.ThrowIfInvalidName(name, "a resource name")}");
        return new(_app, Name, type, new ResourceName(name), null);
    }
}

using System;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// References workloads declared by another application.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API exposes a concrete section to provide its typed verbs.
public sealed class ExistingWorkloadsSection
{
    private readonly ExistingApplication _application;

    internal ExistingWorkloadsSection(ExistingApplication application)
    {
        _application = application;
    }

    /// <summary>References a workload in another application.</summary>
    /// <param name="name">The name of the resource.</param>
    /// <returns>The referenced workload.</returns>
    /// <exception cref="ArgumentException">A supplied name or declaration value is invalid.</exception>
    public Workload GetWorkload(string name) => new(_application.Reference(Workload.Type, name));
}

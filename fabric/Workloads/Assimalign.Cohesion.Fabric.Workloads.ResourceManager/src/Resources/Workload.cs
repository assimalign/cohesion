using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Represents a low-level workload declared from a program or image.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring API uses a concrete resource handle to expose its type-specific members.
public sealed class Workload : ProgramResource
{
    internal static ResourceTypeName Type => WorkloadResourceTypes.Workloads;

    /// <summary>
    /// Gets the defaults supplied by the workload type.
    /// </summary>
    public static ProgramDescriptor Descriptor { get; } = new() { Class = WorkloadClass.Stateless, HasScale = true };

    internal Workload(ResourceIdentity identity) : base(identity, Descriptor)
    {
    }

    /// <summary>
    /// Gets the workload's URL output.
    /// </summary>
    public Output<string> Url => OutputOf<string>("url");
}

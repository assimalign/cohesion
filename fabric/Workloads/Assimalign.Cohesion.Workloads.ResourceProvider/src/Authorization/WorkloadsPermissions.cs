using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides permissions for low-level workloads.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete group carries the area's named permission catalog.
public sealed class WorkloadsPermissions : Permission.Group
{
    internal WorkloadsPermissions()
    {
    }

    /// <summary>Gets the permission to read a workload.</summary>
    public Permission Read => Define(Workload.Type, "read");

    /// <summary>Gets the permission to restart a workload.</summary>
    public Permission Restart => Define(Workload.Type, "actions/restart");

    /// <summary>Gets the permission to scale a workload.</summary>
    public Permission Scale => Define(Workload.Type, "actions/scale");

    /// <summary>Gets the permission to pause a workload.</summary>
    public Permission Pause => Define(Workload.Type, "actions/pause", sensitive: true);

    /// <summary>Gets the permission to resume a workload.</summary>
    public Permission Resume => Define(Workload.Type, "actions/resume", sensitive: true);
}

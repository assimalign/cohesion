namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Provides predefined roles for low-level workloads.
/// </summary>
public sealed class WorkloadsRoles : PredefinedRole.Group
{
    internal WorkloadsRoles() : base("Cohesion.Workloads")
    {
    }

    /// <summary>Gets the role that can read, restart and scale a workload.</summary>
    public PredefinedRole Operator => Define("Operator");
}

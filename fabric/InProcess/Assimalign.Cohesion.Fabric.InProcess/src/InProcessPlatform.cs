using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.InProcess.Internal;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

namespace Assimalign.Cohesion.Fabric.InProcess;

/// <summary>
/// The platform contract for running an application's programs in one process during local development.
/// </summary>
/// <remarks>
/// This build registers the fault classifier and typed workload extension and publishes the workload
/// capabilities. It does not run programs yet: driver registration, the workload driver and the program bridge come later.
/// </remarks>
public sealed class InProcessPlatform : FabricPlatform
{
    /// <summary>
    /// Gets the platform's name, <c>inprocess</c>.
    /// </summary>
    public static PlatformName PlatformName { get; } = new("inprocess");

    internal static FabricApplicationTarget AuthoringPlatform { get; } = FabricApplicationTarget.Define(PlatformName.Value, "InProcess");

    /// <summary>
    /// Gets the platform contract version this build serves.
    /// </summary>
    public static ApiVersion PlatformContractVersion { get; } = new("2026-12-01");

    /// <summary>
    /// Gets what the platform does with each portable workload field: programs only, one
    /// replica, no isolation, and mounts, state, and probes emulated.
    /// </summary>
    public static WorkloadCapabilities WorkloadCapabilities { get; } = new(
        ProgramSource: WorkloadSupport.Native,
        ImageSource: WorkloadSupport.Unsupported,
        MaxReplicas: 1,
        PersistentMounts: WorkloadSupport.Emulated("A mount is a directory under the application's content root."),
        Stateful: WorkloadSupport.Emulated("One instance; its state is a local directory that survives restarts."),
        OneShotTasks: WorkloadSupport.Native,
        Probes: WorkloadSupport.Emulated("Probed over loopback by the platform, not by an orchestrator."),
        Isolation: WorkloadIsolation.None);

    /// <inheritdoc />
    public override PlatformName Name => PlatformName;

    /// <inheritdoc />
    public override ApiVersion ContractVersion => PlatformContractVersion;

    /// <summary>Registers the in-process fault classifier and workload extension.</summary>
    /// <param name="platform">The platform registry receiving the registrations.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="platform"/> is null.</exception>
    /// <exception cref="System.InvalidOperationException">Configuration has ended, the platform is different, or the workload extension is already registered.</exception>
    public override void Configure(IFabricPlatformRegistry platform)
    {
        System.ArgumentNullException.ThrowIfNull(platform);

        platform
            .AddFaultClassifier(new InProcessFaultClassifier())
            .AddOptionsReader(new InProcessWorkloadExtension());
    }
}

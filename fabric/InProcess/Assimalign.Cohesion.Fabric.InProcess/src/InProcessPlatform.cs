using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.Fabric.InProcess.Internal;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

namespace Assimalign.Cohesion.Fabric.InProcess;

/// <summary>
/// The platform contract for running an application's programs in one process during local development.
/// </summary>
public sealed class InProcessPlatform : FabricPlatform
{
    private readonly FrozenDictionary<string, Func<string?, string[], Task<int>>> _programs;

    /// <summary>
    /// Creates an in-process platform with no program bindings.
    /// </summary>
    public InProcessPlatform()
    {
        _programs = FrozenDictionary<string, Func<string?, string[], Task<int>>>.Empty;
    }

    /// <summary>
    /// Creates an in-process platform with the program bridges supplied by the application.
    /// </summary>
    /// <param name="programs">Maps workload program names to generated <c>RunTierAsync</c> method groups.</param>
    /// <exception cref="ArgumentNullException"><paramref name="programs"/> is null or contains a null bridge.</exception>
    /// <exception cref="ArgumentException">A program name is empty or white space.</exception>
    public InProcessPlatform(IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> programs)
    {
        ArgumentNullException.ThrowIfNull(programs);
        foreach (var program in programs)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(program.Key, nameof(programs));
            ArgumentNullException.ThrowIfNull(program.Value, nameof(programs));
        }

        _programs = programs.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets the platform's name, <c>inprocess</c>.
    /// </summary>
    public static PlatformName PlatformName { get; } = new("inprocess");

    internal static FabricApplicationTarget AuthoringPlatform { get; } = FabricApplicationTarget.Create(PlatformName.Value, "InProcess");

    /// <summary>
    /// Gets the platform contract version this build serves.
    /// </summary>
    public static PlatformApiVersion PlatformContractVersion { get; } = new("2026-12-01");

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
    public override PlatformApiVersion Version => PlatformContractVersion;

    /// <summary>
    /// Registers the in-process fault classifier, workload options reader, and driver.
    /// </summary>
    /// <param name="platform">The platform registry receiving the registrations.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="platform"/> is null.</exception>
    /// <exception cref="System.InvalidOperationException">Configuration has ended, the platform is different, or the workload options reader or driver is already registered.</exception>
    public override void Configure(IFabricPlatformRegistry platform)
    {
        ArgumentNullException.ThrowIfNull(platform);

        var classifier = new InProcessFaultClassifier();
        platform
            .AddFaultClassifier(classifier)
            .AddOptionsReader(new InProcessWorkloadExtension())
            .AddDriver<IWorkloadDriver<InProcessWorkloadOptions>>(new InProcessWorkloadDriver(_programs, classifier));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess;

/// <summary>
/// Runs Fabric workloads as programs in this process and applies volumes as local directories.
/// </summary>
public sealed class InProcessPlatform : IResourceManagerPlatform, IAsyncDisposable
{
    private readonly InProcessWorkloadResourceProvider _workloads;

    internal static PlatformName PlatformName { get; } = "inprocess";

    /// <summary>
    /// Creates the platform with the supplied program entry points and content root.
    /// </summary>
    /// <param name="programs">Entry points indexed by their exact program project paths.</param>
    /// <param name="contentRoot">The directory under which local volumes are stored.</param>
    /// <param name="shutdownTimeout">The time allowed for each program to drain. The default is ten seconds.</param>
    /// <exception cref="ArgumentNullException"><paramref name="programs"/> or <paramref name="contentRoot"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="contentRoot"/> is not a valid path.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="shutdownTimeout"/> is outside the range supported by task timers.</exception>
    public InProcessPlatform(
        IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> programs,
        string contentRoot,
        TimeSpan? shutdownTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(programs);
        var root = Path.GetFullPath(contentRoot);
        var timeout = shutdownTimeout ?? TimeSpan.FromSeconds(10);
        if (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(shutdownTimeout));
        }

        _workloads = new InProcessWorkloadResourceProvider(programs, root, timeout);
        Providers = Array.AsReadOnly<IResourceManagerProvider>(
            [_workloads, new InProcessVolumeResourceProvider(root, () => _workloads.IsDisposed)]);
    }

    /// <inheritdoc />
    public PlatformName Name => PlatformName;

    /// <inheritdoc />
    public IReadOnlyList<IResourceManagerProvider> Providers { get; }

    /// <summary>
    /// Requests shutdown in reverse start order and waits up to the configured timeout for each program.
    /// </summary>
    public ValueTask DisposeAsync() => _workloads.DisposeAsync();

    /// <summary>
    /// Waits for the currently tracked program tasks to finish. Call after disposal to join
    /// any programs that exceeded the shutdown timeout.
    /// </summary>
    public Task WaitForProgramsAsync() => _workloads.WaitForProgramsAsync();
}

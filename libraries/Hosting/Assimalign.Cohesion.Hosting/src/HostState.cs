namespace Assimalign.Cohesion.Hosting;

/// <summary>
/// The lifecycle state of an <see cref="IHost"/>.
/// </summary>
/// <remarks>
/// A run can join a starting or started host. Only one run can be active.
/// Start and run throw <see cref="System.ObjectDisposedException"/> once disposal begins.
/// Stop throws it once disposal finishes.
/// </remarks>
public enum HostState
{
    /// <summary>
    /// The host has never started. A start is allowed. A stop does nothing.
    /// </summary>
    Idle = 0,

    /// <summary>
    /// The host is starting. Another start or a stop returns immediately.
    /// Disposal requests cancellation and waits for startup to finish.
    /// </summary>
    Starting,

    /// <summary>
    /// Every service has started. Another start returns immediately. A stop begins the drain.
    /// Disposal waits for the started hook before stopping the host.
    /// </summary>
    Started,

    /// <summary>
    /// Services are stopping. Start and run throw <see cref="System.InvalidOperationException"/>.
    /// Another stop returns immediately. Disposal waits for the stop.
    /// </summary>
    Stopping,

    /// <summary>
    /// The drain has ended. A restart can begin even while the stopped hook finishes.
    /// A stop does nothing.
    /// </summary>
    Stopped,

    /// <summary>
    /// Startup failed and rollback has finished. A retry can begin even while the host
    /// reports the failure. A stop does nothing.
    /// </summary>
    Failed,
}

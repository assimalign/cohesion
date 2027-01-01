namespace Assimalign.Cohesion.Connections.Tcp;

/// <summary>
/// Provides socket-tuning options for <see cref="TcpConnectionFactory"/>.
/// </summary>
public sealed class TcpConnectionFactoryOptions
{
    /// <summary>
    /// Lets a reader wait up to one millisecond for a quick reply itself before it yields to the thread pool.
    /// </summary>
    /// <remarks>
    /// Defaults to false. No pipes stand between the socket and the application, so
    /// <see cref="WaitForDataBeforeAllocatingBuffer"/>, <see cref="MaxWriteBufferSize"/>,
    /// <see cref="UnsafePreferInLineScheduling"/> and <see cref="WaitOnPacketIngestion"/> have no effect.
    /// </remarks>
    public bool UseConnectionThreads { get; set; }

    /// <summary>
    /// Wait until there is data available to allocate a buffer. Setting this to false
    /// can increase throughput at the cost of increased memory usage.
    /// </summary>
    /// <remarks>
    /// Defaults to true.
    /// </remarks>
    public bool WaitForDataBeforeAllocatingBuffer { get; set; } = true;

    /// <summary>
    /// Set to false to enable Nagle's algorithm for all connections.
    /// </summary>
    /// <remarks>
    /// Defaults to true.
    /// </remarks>
    public bool NoDelay { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum unconsumed incoming bytes the transport will buffer.
    /// </summary>
    /// <remarks>
    /// Defaults to '1024 * 1024'.
    /// </remarks>
    public long? MaxReadBufferSize { get; set; } = 1024 * 1024;

    /// <summary>
    /// Gets or sets the maximum outgoing bytes the transport will buffer before applying write back-pressure.
    /// </summary>
    /// <remarks>
    /// Defaults to '64 * 1024'.
    /// </remarks>
    public long? MaxWriteBufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// In-line application and transport continuations instead of dispatching to the thread-pool.
    /// </summary>
    /// <remarks>
    /// This will run application code on the IO thread which is why this is unsafe.
    /// It is recommended to set the DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS environment variable to '1' when using this setting to also in-line the completions
    /// at the runtime layer as well.
    /// This setting can make performance worse if there is expensive work that will end up holding onto the IO thread for longer than needed.
    /// Test to make sure this setting helps performance.
    /// </remarks>
    public bool UnsafePreferInLineScheduling { get; set; }

    /// <summary>
    /// Specifies whether the transport should wait for data to arrive after a connection is
    /// initialized before starting to ingest packets.
    /// </summary>
    /// <remarks>
    /// Defaults to 'true'.
    /// </remarks>
    public bool WaitOnPacketIngestion { get; set; } = true;

    /// <summary>
    /// The default options.
    /// </summary>
    public static TcpConnectionFactoryOptions Default { get; } = new TcpConnectionFactoryOptions();
}

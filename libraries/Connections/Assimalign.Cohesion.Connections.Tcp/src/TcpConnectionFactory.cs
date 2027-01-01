using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Tcp.Internal;

namespace Assimalign.Cohesion.Connections.Tcp;

/// <summary>
/// Establishes outbound, reliable, ordered single-stream TCP connections to a remote endpoint.
/// </summary>
/// <remarks>
/// Each call to <see cref="DuplexConnectionFactory.ConnectAsync(EndPoint, CancellationToken)"/> connects a
/// fresh socket and returns a live connection.
/// <see cref="DnsEndPoint"/> values use the socket constructor that selects IPv4 or dual-mode IPv6
/// according to platform support so name resolution is not constrained by an unspecified address family.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("TcpConnectionFactory")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class TcpConnectionFactory : DuplexConnectionFactory
{
    private readonly TcpConnectionFactoryOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="TcpConnectionFactory"/> class with default options.
    /// </summary>
    public TcpConnectionFactory()
        : this(TcpConnectionFactoryOptions.Default)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TcpConnectionFactory"/> class.
    /// </summary>
    /// <param name="options">The socket-tuning options for outbound connections.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    public TcpConnectionFactory(TcpConnectionFactoryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
    }

    /// <inheritdoc />
    public override ConnectionCapabilities Capabilities { get; } = new ConnectionCapabilities(
        ConnectionProtocol.Tcp,
        ConnectionDelivery.Stream,
        IsReliable: true,
        IsOrdered: true,
        IsMultiplexed: false,
        ConnectionSecurity.None);

    /// <inheritdoc />
    protected override async ValueTask<IDuplexConnection> ConnectCoreAsync(EndPoint endPoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endPoint);

        if (_options.UseConnectionThreads && endPoint is DnsEndPoint dns)
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(dns.Host, dns.AddressFamily, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < addresses.Length; i++)
            {
                try
                {
                    return await ConnectCoreAsync(new IPEndPoint(addresses[i], dns.Port), cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException) when (i + 1 < addresses.Length)
                {
                    // The next address may use another family and needs a fresh socket.
                }
            }

            throw new SocketException((int)SocketError.HostNotFound);
        }

        Socket socket = endPoint switch
        {
            UnixDomainSocketEndPoint => new Socket(
                endPoint.AddressFamily,
                SocketType.Stream,
                ProtocolType.Unspecified),
            DnsEndPoint => new Socket(SocketType.Stream, ProtocolType.Tcp),
            /*
                We're passing "ownsHandle: true" here even though we don't necessarily
                own the handle because Socket.Dispose will clean-up everything safely.
                If the handle was already closed or disposed then the socket will
                be torn down gracefully, and if the caller never cleans up their handle
                then we'll do it for them.
            */
            FileHandleEndPoint fileHandle => new Socket(new SafeSocketHandle((IntPtr)fileHandle.FileHandle, ownsHandle: true)),
            _ => new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        };

        if (endPoint is IPEndPoint ip && ip.Address == IPAddress.IPv6Any)
        {
            socket.DualMode = true;
        }

        if (_options.UseConnectionThreads)
        {
            try
            {
                await ConnectNonBlockingAsync(socket, endPoint, cancellationToken).ConfigureAwait(false);
                if (socket.LocalEndPoint is IPEndPoint)
                {
                    socket.NoDelay = _options.NoDelay;
                }

                return new ThreadedTcpConnection(socket, isClient: true, _options.MaxReadBufferSize, default);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        SocketPipeOptionsContext pipeOptions = SocketPipeOptionsFactory.CreateSocketPipeOptions(
            _options.MaxReadBufferSize,
            _options.MaxWriteBufferSize,
            _options.UnsafePreferInLineScheduling);

        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken);

            if (socket.LocalEndPoint is IPEndPoint)
            {
                socket.NoDelay = _options.NoDelay;
            }

            TcpConnectionSettings settings = new()
            {
                PipeOptions = pipeOptions,
                WaitForDataBeforeAllocatingBuffer = _options.WaitForDataBeforeAllocatingBuffer
            };

            // The pipe options context is created per connection here, so its lifetime is bound
            // to the connection as an owned resource.
            // Factory-dialed connections carry no listener id; client connections are identified
            // by their ConnectionId and remote endpoint.
            return new TcpConnection(socket, settings, default, pipeOptions);
        }
        catch
        {
            pipeOptions.Dispose();
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a new <see cref="TcpConnectionFactory"/> configured by the supplied delegate.
    /// </summary>
    /// <param name="configure">A delegate used to configure the factory options.</param>
    /// <returns>A new <see cref="TcpConnectionFactory"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
    public static TcpConnectionFactory Create(Action<TcpConnectionFactoryOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        TcpConnectionFactoryOptions options = new();
        configure.Invoke(options);

        return new TcpConnectionFactory(options);
    }

    // Even ConnectAsync can leave the socket registered for asynchronous events on Unix.
    // Poll both success and failure without tying up a caller while connecting to a distant host.
    private static async ValueTask ConnectNonBlockingAsync(Socket socket, EndPoint endpoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        socket.Blocking = false;
        try
        {
            socket.Connect(endpoint);
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
        {
            while (!socket.Poll(0, SelectMode.SelectWrite) && !socket.Poll(0, SelectMode.SelectError))
            {
                await Task.Delay(1, cancellationToken).ConfigureAwait(false);
            }

            int error = (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
            if (error != 0 || !socket.Connected)
            {
                throw new SocketException(error != 0 ? error : (int)SocketError.NotConnected);
            }
        }
    }

    private sealed class DebugView
    {
        private readonly TcpConnectionFactory _target;

        public DebugView(TcpConnectionFactory value)
        {
            _target = value;
        }

        public ConnectionCapabilities Capabilities => _target.Capabilities;
    }
}

using System;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.NamedPipes.Internal;

namespace Assimalign.Cohesion.Connections.NamedPipes;

/// <summary>
/// Listens for inbound, reliable, ordered single-stream named-pipe connections on a local pipe name
/// (the Windows-native local IPC equivalent of a Unix domain socket listener).
/// </summary>
/// <remarks>
/// Await <see cref="BindAsync(CancellationToken)"/> to reserve the pipe name and create the initial
/// server instance before calling <see cref="AcceptAsync(CancellationToken)"/>.
/// Each accept consumes a <see cref="NamedPipeServerStream"/> instance, and the next accept creates
/// a fresh instance that shares the name, so the listener keeps serving new clients as prior connections
/// stay live. Access control is applied at creation time via <see cref="NamedPipeConnectionListenerOptions.PipeSecurity"/>
/// (Windows) or <see cref="NamedPipeConnectionListenerOptions.CurrentUserOnly"/>.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("NamedPipeConnectionListener {Id,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class NamedPipeConnectionListener : DuplexConnectionListener
{
    // Teardown and cancellation can be normal paths; resolve resource text once.
    private static readonly string _listenerDisposedMessage = ErrorMessages.ListenerDisposed;

    private readonly NamedPipeConnectionListenerOptions _options;
    private readonly NamedPipeEndPoint _endPoint;
    private readonly ListenerId _listenerId = ListenerId.New();
    private readonly Lock _gate = new();

    private NamedPipeServerStream? _pendingStream;
    private bool _acceptPending;
    private bool _isBound;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="NamedPipeConnectionListener"/> class.
    /// </summary>
    /// <param name="options">The binding and pipe-tuning options for the listener.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="NamedPipeConnectionListenerOptions.EndPoint"/> is <see langword="null"/> or
    /// names a pipe on a non-local host (a server can only be created on the local host).
    /// </exception>
    public NamedPipeConnectionListener(NamedPipeConnectionListenerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.EndPoint is null)
        {
            throw new ArgumentException(ErrorMessages.ListenerEndpointRequired, nameof(options));
        }

        if (!options.EndPoint.IsLocal)
        {
            throw new ArgumentException(
                ErrorMessages.ListenerHostNotLocal,
                nameof(options));
        }

        _options = options;
        _endPoint = options.EndPoint;
    }

    /// <inheritdoc />
    public override ListenerId Id => _listenerId;

    /// <inheritdoc />
    public override EndPoint EndPoint => _endPoint;

    /// <inheritdoc />
    public override ConnectionCapabilities Capabilities { get; } = new ConnectionCapabilities(
        ConnectionProtocol.NamedPipe,
        ConnectionDelivery.Stream,
        IsReliable: true,
        IsOrdered: true,
        IsMultiplexed: false,
        ConnectionSecurity.None);

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">Thrown when the listener has been disposed.</exception>
    public override ValueTask BindAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (_isBound)
            {
                return ValueTask.CompletedTask;
            }

            _pendingStream = CreateServerStream();
            _isBound = true;
            NamedPipeConnectionEventSource.Log.ListenerBound(_listenerId, _endPoint);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// Thrown when the listener has not been bound or another accept is already pending.
    /// </exception>
    protected override async ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (!_isBound)
            {
                throw new InvalidOperationException(ErrorMessages.ListenerNotBound);
            }
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;

            lock (_gate)
            {
                if (_isDisposed)
                {
                    break;
                }

                if (_acceptPending)
                {
                    throw new InvalidOperationException(ErrorMessages.AcceptAlreadyPending);
                }

                server = _pendingStream ?? CreateServerStream();
                _pendingStream = server;
                _acceptPending = true;
            }

            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ClearPendingAccept(server);
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            catch (IOException)
            {
                // The client aborted before the handshake completed; retry with a fresh instance.
                ClearPendingAccept(server);
                await server.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            catch (ObjectDisposedException)
            {
                // The listener was disposed while this accept was waiting.
                ClearPendingAccept(server);
                continue;
            }

            NamedPipeConnection connection = new(server, _listenerId, _endPoint, _endPoint);

            lock (_gate)
            {
                if (ReferenceEquals(_pendingStream, server))
                {
                    _pendingStream = null;
                }

                _acceptPending = false;

                if (_isDisposed)
                {
                    // The listener was disposed after the client connected but before it was tracked.
                    _ = connection.DisposeAsync();
                    break;
                }

            }

            return connection;
        }

        throw new OperationCanceledException(
            _listenerDisposedMessage,
            cancellationToken);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        NamedPipeServerStream? pending;
        bool wasBound;

        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            wasBound = _isBound;
            _isBound = false;
            _acceptPending = false;
            pending = _pendingStream;
            _pendingStream = null;
        }

        // Disposing the in-flight listening instance unblocks a pending WaitForConnectionAsync.
        if (pending is not null)
        {
            await pending.DisposeAsync().ConfigureAwait(false);
        }

        if (wasBound)
        {
            NamedPipeConnectionEventSource.Log.ListenerClosed(_listenerId);
        }
    }

    /// <summary>
    /// Creates a new <see cref="NamedPipeConnectionListener"/> configured by the supplied delegate.
    /// </summary>
    /// <param name="configure">A delegate used to configure the listener options.</param>
    /// <returns>A new <see cref="NamedPipeConnectionListener"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
    public static NamedPipeConnectionListener Create(Action<NamedPipeConnectionListenerOptions> configure)
        => new(NamedPipeConnectionListenerOptions.Create(configure));

    private void ClearPendingAccept(NamedPipeServerStream server)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pendingStream, server))
            {
                _pendingStream = null;
            }

            _acceptPending = false;
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        PipeOptions pipeOptions = PipeOptions.Asynchronous;

        if (_options.WriteThrough)
        {
            pipeOptions |= PipeOptions.WriteThrough;
        }

        if (OperatingSystem.IsWindows())
        {
            NamedPipeServerStream? secured = TryCreateSecuredServerStream(pipeOptions);

            if (secured is not null)
            {
                return secured;
            }
        }

        if (_options.CurrentUserOnly)
        {
            pipeOptions |= PipeOptions.CurrentUserOnly;
        }

        return new NamedPipeServerStream(
            _endPoint.PipeName,
            PipeDirection.InOut,
            _options.MaxServerInstances,
            PipeTransmissionMode.Byte,
            pipeOptions,
            _options.InputBufferSize,
            _options.OutputBufferSize);
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream? TryCreateSecuredServerStream(PipeOptions pipeOptions)
    {
        if (_options.PipeSecurity is null)
        {
            return null;
        }

        // An explicit ACL fully specifies access, so CurrentUserOnly (which sets its own ACL) is not
        // combined with it.
        return NamedPipeServerStreamAcl.Create(
            _endPoint.PipeName,
            PipeDirection.InOut,
            _options.MaxServerInstances,
            PipeTransmissionMode.Byte,
            pipeOptions,
            _options.InputBufferSize,
            _options.OutputBufferSize,
            _options.PipeSecurity);
    }

    private sealed class DebugView
    {
        private readonly NamedPipeConnectionListener _target;

        public DebugView(NamedPipeConnectionListener value)
        {
            _target = value;
        }

        public ListenerId Id => _target.Id;
        public EndPoint EndPoint => _target.EndPoint;
        public ConnectionCapabilities Capabilities => _target.Capabilities;
        public global::System.Collections.Generic.IReadOnlyCollection<global::Assimalign.Cohesion.Connections.IDuplexConnection> Connections => _target.Connections;
    }
}

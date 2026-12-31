# Assimalign.Cohesion.Connections.Tcp — Overview

## Purpose

The socket-backed stream driver for the Cohesion Connections contracts. It produces reliable, ordered,
single-stream connections over a `System.Net.Sockets.Socket` and is the default production transport for
HTTP/1.1 and HTTP/2. One driver serves both TCP-over-IP and Unix domain sockets — the same socket data
path, differing only in the endpoint and address family — plus adoption of a listening socket handed off
by a parent process (socket activation).

## Scope

- `TcpConnectionListener` — the accept side: binds explicitly through `BindAsync` and produces live
  `DuplexConnection`s. Binds an `IPEndPoint`, a `UnixDomainSocketEndPoint` (with socket-file lifecycle), or
  adopts a `FileHandleEndPoint` (inherited descriptor).
- `TcpConnectionFactory` — the dial side: connects an outbound socket to any of the same endpoint forms.
- `TcpConnectionListenerOptions` / `TcpConnectionFactoryOptions` — backlog, Nagle, IO-queue count,
  read/write buffer thresholds, and scheduling.

Local IPC is served here via Unix domain sockets; the Windows-native equivalent is the sibling
`Assimalign.Cohesion.Connections.NamedPipes` driver.

## Choosing how to wait

Leave `UseConnectionThreads` off for asynchronous pipe pumps. Turn it on for a listener
serving frequent short request/reply exchanges. Each busy connection can use a background
thread and its stack, up to 256 workers across listeners. One more thread watches each 128
idle sockets. On the factory, the same option lets a calling thread wait up to one
millisecond for a quick reply. It backs off on slow replies and limits simultaneous waits
to 64. Avoid that option on latency-sensitive caller threads. The two choices are independent
and work through TLS. Both use direct sends and bypass the pipe scheduler, write
threshold and allocation tuning options. See [socket ownership](DESIGN.md#direct-socket-ownership).

## Dependencies

- `Assimalign.Cohesion.Connections` — the contracts this driver implements; its duplex-pipe wiring
  and pool-owning pipe options are compiled in from that library's `shared/` folder
  (`CohesionSharedSource`).
- `Assimalign.Cohesion.Core` — `FileHandleEndPoint` and shared primitives.
- `System.Net.Sockets` and `System.IO.Pipelines` from the shared framework. No third-party packages, no
  reflection.

## Usage

```csharp
// Bind to port zero so the OS assigns an available port.
await using TcpConnectionListener listener = TcpConnectionListener.Create(
    options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
await listener.BindAsync(cancellationToken);
ValueTask<IDuplexConnection> accept = listener.AcceptAsync(cancellationToken);

TcpConnectionFactory factory = new();
await using IDuplexConnection dialed = await factory.ConnectAsync(listener.EndPoint, cancellationToken);
await using IDuplexConnection accepted = await accept;

// A Unix domain socket uses the same bind and accept sequence.
await using TcpConnectionListener uds = TcpConnectionListener.Create(
    options => options.EndPoint = new UnixDomainSocketEndPoint("/tmp/cohesion.sock"));
await uds.BindAsync(cancellationToken);
```

## Diagnostics

Listener and connection lifecycle events, back-pressure and reset detail, errors, skipped accepts,
accept back-offs while the process is out of descriptors or buffers, and connection counters are reported
through the driver's internal event source, `Assimalign.Cohesion.Connections.Tcp`. Enable it
by name in `dotnet-trace` / `dotnet-counters`, or forward it into an application's logging with
`Assimalign.Cohesion.Logging.EventSource`. The event table is in [DESIGN.md](DESIGN.md#diagnostics).

See [DESIGN.md](DESIGN.md) for the data path, the endpoint bind switch, the Unix domain socket file
lifecycle, socket activation, and honest protocol stamping.

The driver participates in the common `IConnection` identity, feature, and lifecycle hierarchy.
Listeners expose a stable `Id` and live `Connections`. Entries disappear on closure; disposing
the listener leaves accepted connections open for their owners to dispose. `ConnectionClosed`
fires on abort, observed peer closure, and no later than local disposal.

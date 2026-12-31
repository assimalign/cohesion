# Assimalign.Cohesion.Connections.Tcp Design

## Design Intent

The socket-backed stream driver for the Cohesion Connections contracts. It implements
`IDuplexConnectionListener` / `IDuplexConnectionFactory` producing reliable, ordered, single-stream `IDuplexConnection`s
over a connected `System.Net.Sockets.Socket`. It is the default production transport for HTTP/1.1 and
HTTP/2 and the reference implementation of the socket receive/send pump loops the other stream drivers
are modeled against.

Despite the `Tcp` name, this one driver serves **two socket families**: TCP over IP, and Unix domain
sockets. They differ only in the endpoint and address family — the socket, the pump loops, the duplex
pipe, and the connection lifecycle are identical — so folding UDS into this driver (rather than a
separate package) avoids duplicating the entire socket data path. A third endpoint form,
`FileHandleEndPoint`, adopts a listening socket handed off by a parent process (socket activation).

## Data Path

By default each connection owns two pump loops moving bytes between the socket and the
consumer-facing duplex pipe (`DuplexPipePair`, compiled in from the contracts library's `shared/`
folder):

- **Receive loop** reads from the socket into the transport-output pipe writer, applying back-pressure
  when the consumer is slow (the flush pauses the loop).
- **Send loop** reads from the transport-input pipe reader and writes to the socket via a pooled sender.

`connection.Input` is what the peer sent; `connection.Output` is what you send. The mirrored pump ends
live in the compiled-in `DuplexPipePair` and never surface on the connection contract. Socket tuning (adaptive memory
pool block size, IO-queue schedulers, read/write buffer thresholds) comes from
`SocketPipeOptionsFactory` and is shared per listener across its connections.

### Socket operations are their own value-task sources

The pump loops await reusable socket operations (`SocketPipeAsyncArgs`, the receiver and the pooled
senders) that implement `IValueTaskSource` themselves, so a steady-state receive or send allocates
nothing. The awaiter and the socket completion race: either can run first, and both can run at once.
The awaiter publishes its continuation's state and then the continuation itself through a
compare-exchange; the completion path reads the state only after it has observed the continuation,
with acquire reads. A continuation is therefore always scheduled with its own state and exactly once.

The opposite order (#1093) read the state before the continuation. A completion that read a null
state and then lost the race to a registration scheduled that continuation with null. An async
method's continuation is the runtime's state-machine callback, which rejects any other state with "An
unexpected state object was encountered" on a thread-pool thread, where the exception ends the process.
`SocketPipeAsyncArgsTests` races the two paths 50,000 times; before the fix about one in seven
thousand continuations received the wrong state.

### Connection threads

The listener and factory opt in separately with `UseConnectionThreads`. Both expose the usual
single-reader, single-writer pipe interface. The socket stays nonblocking and uses synchronous
operations, including connect. On Unix even one asynchronous socket operation can keep the event
engine involved in subsequent traffic. DNS resolution and waiting for a connect to finish can
still yield. The factory asks for the outcome of a connect about once a millisecond, which the
timer of Windows can stretch to 15. Listening sockets continue to use asynchronous accept.

Two kinds of threads wait for bytes. A watcher waits for many sockets at once, and a worker serves
one connection at a time. Server and client sockets share the watchers.

A server socket starts with a watcher. Its first request, and each one that comes within 100 ms of
the bytes before it, goes to a named background worker, which receives and completes a reusable
read operation inline. A request after a longer pause stays with the watcher, and the thread pool
runs it. Thousands of connections that are used once a second therefore occupy no workers.

The awaiter carries its own execution context. When the application yields, control unwinds to the
worker loop, keeping stack depth independent of request count. If the application resumed on the
pool after waiting for something else, the worker can already be polling or reading ahead. The
next read returns available data immediately or leaves a continuation.

When the worker limit is reached or more workers than processors are busy, a session that
repeatedly resumes elsewhere can continue on the pool. The worker still polls and receives on that
same connection. If at least two of the last eight reads were followed by a read on another
thread, the worker queues the continuation. This limits contention among asynchronous writers
without making the pool resume every synchronous query. Inline delivery resumes as these handoffs
age out.

After 100 ms without incoming bytes the worker returns to a process-wide free list. The most
recently freed worker is reused first. Free workers exit after ten seconds. When all 256 workers
are busy, or the system refuses another thread, the watcher receives and the pool runs the
request. After a refusal the process asks for no new worker thread for one second.

The reader retains examined bytes until consumed and the current snapshot until `AdvanceTo`. The
read threshold limits unexamined data, so a parser can request the rest of a partial message. A
full buffer receives again when half of the threshold is free, like the pipes of the pumps. A
consumer that takes a long answer in small pieces, more slowly than it arrives, would otherwise
wake the watcher for each piece. As with the pumps, a full buffer delays observing a FIN behind it
until the consumer advances or completes the reader.

On clients, up to 64 callers in the process can each poll for a reply for one millisecond. A
connection polls only while its last reads waited less than that on average (`ReplyWaits`). Each
wait moves this mean by an eighth and counts for at most four milliseconds, so one slow reply among
quick ones changes nothing, three in a row end the polling and about ten quick ones start it again.
Waits at the watcher count too. A poll that misses holds its thread for nothing, which costs most
when many requests are under way. A connection worker never polls for another connection. A read
without a poll leaves the socket with the watcher and wakes nobody. A late reply resumes its reader
on the pool. Between calls a client has no polling thread. The watcher takes the socket back after
100 ms of inactivity to detect a disconnected server.

Writes send on the calling thread, with no separate output pump or pipe threshold. A short send
leaves a copy of the unsent bytes. The watcher retries on writability and completes the flush
asynchronously when the kernel accepts the last byte. No caller waits in a blocking send.
Canceling a flush cancels its wait and preserves byte order. TLS uses this same path through
`DuplexPipeStream` and `SslStream`.

Completing `Output` with an error reports it through `ConnectionError` and aborts the connection.
Completing `Input` ends the connection at the next bytes from the peer. An error given to it is
reported at that moment.

### Watchers

A ready socket costs its watcher a round over all of its connections. A watcher therefore covers
up to 128 of them, and the next connection starts another watcher. A watcher that has had no
connection for ten seconds ends. When the system refuses the sockets or the thread for another
watcher, the existing ones take more connections. Only without any watcher does the connection
fail: a connect throws a `SocketException`, and a listener drops the accepted socket and goes on
accepting.

Each round rebuilds the socket lists from the state of the connections and reads it without their
gates, which a busy connection holds often. Whoever adds an interest (a new connection, a read
that starts to wait, unsent output, room in a full buffer) changes the state first and then wakes
the watcher. A pair of loopback datagram sockets interrupts its wait. No datagram is sent while
the watcher is between two waits, because it reads the state again before the next one.

A worker can run one statement for minutes, and a connection that has just been used still holds
its socket or an empty buffer. Such connections are looked at every 100 ms, so that a quiet socket
returns to the watcher and a peer's end is noticed during the statement. A client takes its socket
back for a poll without waking the watcher. The wait in progress still covers the socket and
reports the peer's end. With parked connections only, the watcher sleeps until bytes or a signal
arrive. It also wakes once a second to make up for a lost datagram. A parked socket retains no
empty read buffer. Pending input and output keep their bytes.

### Direct socket ownership

With `UseConnectionThreads`, both pipe endpoints work directly on one nonblocking socket. Read
ownership and socket lifetime are separate. The connection gate protects transfers of ownership,
the short nonblocking sends and receives, and the buffer cursors. No poll, select, application
continuation or cancellation callback runs under the gate.

```mermaid
stateDiagram-v2
    [*] --> Watched: accept
    [*] --> Caller: connect
    Watched --> Worker: request without a long pause before it
    Worker --> Watched: idle, full buffer or long application call
    Caller --> Watched: reply late or connection idle
    Watched --> Caller: client starts to poll
    Watched --> Watched: read ahead or pool fallback
    Worker --> Stopped: shutdown
    Caller --> Stopped: shutdown
    Watched --> Stopped: shutdown
    Stopped --> Released: watcher detached and no Poll in progress
```

A select entry is a snapshot. Only the current owner can receive, so the watcher checks ownership
again after select. A worker marks the interval it spends in Poll. When application code runs on
it for too long the watcher can take over reading, even if no read is pending. A worker that
returns to find ownership changed leaves the connection with the watcher. The watcher can
independently monitor writability on any connection.

The first shutdown (abort, peer end or drained output) stops admission of socket operations and
calls Shutdown in both directions. Abort discards unsent output. Graceful disposal allows pending
sends to finish within the close timeout before escalating to abort. Shutdown wakes Poll and
signals the watcher. The watcher drops its reference only outside Select. Whichever of the last
poller and the watcher releases its reference last disposes the socket exactly once. A worker
executing application code outside Poll has no reference to release and cannot delay the close.

## Endpoint Handling (the bind switch)

`TcpConnectionListener.BindAsync` acquires the endpoint explicitly and is idempotent while the listener
is active. Until binding succeeds, `AcceptAsync` throws `InvalidOperationException`. This keeps
socket acquisition, Unix socket file cleanup and descriptor adoption in the host's startup path.
The endpoint form selects the bind strategy.

| Endpoint | Socket | Bind behavior |
|---|---|---|
| `IPEndPoint` | `Stream`/`Tcp`, `DualMode` when `IPv6Any` | `Bind` + `Listen` |
| `DnsEndPoint` | `Stream`/`Tcp`, IPv4 or dual-mode IPv6 selected by the platform | Factory-only: resolve and connect |
| `UnixDomainSocketEndPoint` | `Stream`/`Unspecified` | delete stale socket file → `Bind` + `Listen` |
| `FileHandleEndPoint` | adopt the inherited descriptor | **no** `Bind`/`Listen` — already listening |

The factory (`TcpConnectionFactory`) uses the same switch to construct the outbound socket, then
`ConnectAsync` in the default mode. A `DnsEndPoint` has `AddressFamily.Unspecified`; its factory
branch therefore uses the address-family-selecting socket constructor so DNS names and socket-facing
URI hosts can resolve to IPv4 or IPv6 without attempting to construct an unspecified-family socket.
With `UseConnectionThreads` the factory resolves the name itself and tries its addresses in order,
each on a fresh socket.

### Unix domain socket file lifecycle

A Unix domain socket bound to a filesystem path leaves a socket special file behind, and a stale file
from a prior unclean shutdown makes `Socket.Bind` fail with `AddressAlreadyInUse` even though nothing is
listening. The listener therefore:

1. **Deletes the stale socket file before binding** (`UnixDomainSocketFile.DeleteStale`), restoring the
   rebind-after-crash behavior a real server needs. This is last-writer-wins: it removes the directory
   entry even if another live socket is bound to it (that socket keeps working until it closes, but the
   name now points at the new listener), matching the crash-recovery goal the acceptance criteria
   specify.
2. **Unlinks the socket file on `DisposeAsync`** — but only the filesystem-backed path this listener
   actually bound. Linux abstract-namespace sockets (paths beginning with `@` or a NUL byte) and
   autobind endpoints have no filesystem entry and are skipped; an inherited `FileHandleEndPoint` socket
   is never unlinked (the parent owns the name).

Platform note: Windows removes its AF_UNIX socket file on close, so stale files are primarily a
Linux/macOS concern; the delete-before-bind step is a harmless no-op when no file is present.

Platform note: on Windows a Unix domain socket can lose an end of stream. About once in 3,000 closes on
the Windows CI runner, the peer's pending receive never completed at end of stream, although `select`
reported the socket readable with no bytes available. Raw sockets reproduced it without any of this
driver's code (2026-12-11), so the defect is in Windows AF_UNIX, not here. The driver's receive loop uses
the same kind of pending receive, so on Windows a peer's close over a Unix domain socket may go unnoticed
until the application writes or disposes. The driver does not work around it, and TCP is not affected.

### Socket activation / file-descriptor hand-off

`FileHandleEndPoint` models systemd `.socket` activation, launchd, or a supervising parent that has
already **bound and listened** on a socket and passed the descriptor to the child. The listener adopts
the descriptor (`new Socket(new SafeSocketHandle(handle, ownsHandle: true))`) and accepts on it
directly. It must **not** re-`Bind` or re-`Listen` — an inherited listening socket is already in the
listening state, and re-binding a custom `EndPoint` that does not serialize would throw. (An earlier
version constructed the socket from the handle but then unconditionally called `Bind`/`Listen`, which
made this path unusable; the bind switch now branches on it.)

## Honest Protocol Stamping

`ConnectionProtocol` is diagnostics-only (consumers gate on `ConnectionCapabilities`, never on protocol
identity), but it must still be *honest*. The driver derives the protocol from the socket's address
family — `AddressFamily.Unix → ConnectionProtocol.UnixDomainSocket`, otherwise
`ConnectionProtocol.Tcp` (`SocketConnectionProtocol.FromAddressFamily`) — and stamps it on:

- the **listener's** `Capabilities` (from the configured endpoint) and the `protocol` payload of its
  `ListenerBound` event (from the bound socket, which also resolves a `FileHandleEndPoint`'s real family);
- every **connection's** `Capabilities` and the `protocol` payload of its `ConnectionOpened` event (from
  the connected socket's family).

So a connection over a Unix domain socket reports `UnixDomainSocket` in its capabilities and event
stream, not `Tcp`. The delivery guarantees (reliable, ordered byte stream, no multiplexing, no
transport security) are identical for both families — only the protocol identity differs.

## Lifecycle and Error Model

A connection is open from construction until one of three paths ends it. The diagram shows the states
the paths move it through; the bullets below say the same in words.

```mermaid
stateDiagram-v2
    [*] --> Open: constructed
    Open --> Closing: DisposeAsync, or Output completed and drained
    Closing --> Closed: DisposeAsync finishes
    Open --> Aborted: Abort, a failed send or receive, or the peer ends the stream
    Closing --> Aborted: close timeout, or a failure while draining
    Closed --> [*]
    Aborted --> [*]
```

- A connection is **live on construction**: the constructor starts the pumps or registers the
  direct socket. The following pump details apply to the default mode. The direct mode uses the
  ownership rules above.
- **Completing `Output`** ends the sending side gracefully: the send loop sends everything written,
  then shuts the socket down in both directions and closes it in its own `finally`, and the state moves
  to `Closing`. It is not a TCP half-close: the driver stops receiving when it closes the socket, so
  bytes the peer sends afterwards are not read.
- **`DisposeAsync` is a graceful close** (RFC 9293 §3.6, #1086). It completes both consumer-facing
  pipes, so the send loop drains and closes the socket as above, then awaits both loops and moves to
  `Closed`. Nothing written before the call is lost. If the send loop cannot drain within the close
  timeout, because the peer stopped reading, disposal aborts the connection, which ends `Aborted`.
  The timeout is five seconds (`TcpConnectionSettings.DefaultCloseTimeout`). It is not a public option;
  only the tests shorten it.
- **`Closed` means the operating system has the bytes, not that the peer read them.** The send loop
  hands everything the pipe holds to one send. Windows completes a send whole while the socket is under
  its `SO_SNDBUF` quota, and the next one too while only one earlier send is still buffered (Microsoft
  KB 214397). So on Windows, a graceful close to a peer that has stopped reading can still drain
  megabytes and end `Closed`: the kernel delivers them after the socket closes, and the close timeout
  applies only once a later send pends. On the Windows CI runner (2026-12-11), one 8 MiB send with a
  4 KiB send buffer, to a peer that never read, completed in 3 ms. Linux and macOS block that send.
- **`Abort(reason)`** is an immediate tear-down (`Aborted`): the socket closes at once, and whatever the
  send loop has not handed to it is discarded.
- `ConnectionClosed` is signaled on abort and observed peer closure, and before disposal returns.
- **During a graceful close the send loop owns the socket.** The receive loop stopping because its input
  completed, or because the peer ended the stream, no longer aborts the connection, which would discard
  the output being drained; a failed receive still does. Outside a graceful close, the peer ending the
  stream still aborts, as it always has.
- **A graceful close is not a lingering close.** The driver does not wait for the peer's FIN before it
  closes the socket. If the peer is still sending at that moment, the unread bytes make the operating
  system reset the connection instead of finishing it, and a reset can discard output the peer has not
  read yet. A protocol that must deliver a last frame while its peer may still be sending stops the peer
  first with its own close handshake (AMQP's `close`, HTTP/2's `GOAWAY`), or reads to the peer's end of
  stream before it disposes.
- Until #1086, `DisposeAsync` aborted first, so bytes flushed just before it could be lost: a Database
  server's terminal error frame, an AMQP server's SASL outcome. `TcpConnectionDisposeTests` disposes
  right after a flush 500 times for each of three payload sizes, over TCP and over a Unix domain
  socket, and requires every byte followed by end of stream each time. Its peer reads by readiness (a
  poll, then a synchronous receive) instead of a pending receive, because of the Windows Unix domain
  socket defect noted above. The tests for a peer that never reads write 64 KiB chunks under a 64 KiB
  write threshold until a flush stays pending, which proves the send loop is stuck on every platform;
  one large write does not stall it on Windows. The HTTP stack's own drain
  wait (#686: complete `Output`, then wait up to 200 ms for the state to leave `Open`) is kept: it is
  now redundant over TCP but harmless, since the drain moves the state to `Closing` as soon as it ends,
  and removing it is a change to the HTTP stack, not to this driver.
- Socket reset/abort conditions are classified by `SocketHelper` and surfaced through the
  `ConnectionException` family (`ConnectionResetException` for resets) so consumers catch one hierarchy.
- The generic listener base owns the live accepted set. Listener disposal releases the listening
  endpoint and its reference to each per-IO-queue pipe-options context, while accepted connections
  remain open. Each accepted connection holds one reference to its shared context, released after
  both pumps finish during connection disposal. This internal reference count adds no per-connection
  wrapper or token registration. Restart constructs a new listener.
- **No client is left connected to nothing when the listener stops.** On Windows an accept is an
  `AcceptEx` into a socket created before the call, and the OS can attach an incoming client to that
  socket before the accept completes. If the accept is cancelled, or the listening socket closes, at that
  moment, .NET reports the failure without closing the socket it created, and the client waits on a
  connection nobody owns until a finalizer runs. A request sent while a host shut down waited out its
  whole timeout this way (#1093). On Windows the listener therefore accepts into a socket it creates
  itself and disposes it on every path that does not return it; Unix accepts with `accept(2)` after the
  connection is queued, so nothing is attached early. The regression test races 100 cancelled accepts
  against connecting clients; before the fix about 40 of them were left open.
- **A client that resets before the accept costs only its own connection.** A client can connect and
  reset (RST) while its connection waits in the accept queue. Windows then fails that accept with
  `ConnectionReset`. BSD-derived stacks, and Linux in some cases, fail it with `ConnectionAborted`;
  Linux usually returns the connection anyway, already reset. `AcceptAsync` treats those two errors as
  the queued connection's own, raises `AcceptSkipped`, and accepts the next connection. This is the
  `IDuplexConnectionListener.AcceptAsync` contract: a failure that belongs to one inbound connection never
  escapes, because a consumer such as the HTTP accept loop treats whatever escapes as the listener's
  end. Until #1308 the error escaped, and one reset stopped an HTTP endpoint. Neither error can recur
  without a new connection, so the retry cannot spin.
- **On Linux, a network error pending on a queued connection is skipped the same way.** Linux
  `accept(2)` passes network errors already pending on the new socket back as the accept's error, and
  its manual says to retry them like `EAGAIN`. `ENETDOWN`, `ENETUNREACH`, `EHOSTDOWN`, `EHOSTUNREACH`,
  `ENOPROTOOPT` and `EOPNOTSUPP` arrive as `NetworkDown`, `NetworkUnreachable`, `HostDown`,
  `HostUnreachable`, `ProtocolOption` and `OperationNotSupported`, and raise `AcceptSkipped`. On
  Windows the same values mean the listening socket failed, so there they still escape. `EOPNOTSUPP`
  also means a listening socket that is not a stream socket, which can never accept, so the skip
  applies only to a stream listener; otherwise an inherited datagram descriptor would spin. The other
  two errors the manual lists, `EPROTO` and `ENONET`, are not skipped: .NET reports them as the generic
  `SocketError.SocketError`, which they share with `ENOMEM`, so they are backed off instead (see
  *Classification works from `SocketError` alone*, below). #1312's acceptance criterion asks for all
  eight to be skipped; these two are the recorded exception.
- **An accepted socket that cannot be set up costs only its own connection.** After the accept, the
  listener reads the socket's local endpoint, sets `TCP_NODELAY` on a TCP socket, and wraps it in a
  connection. Those calls can fail for the one connection: on macOS, setting `TCP_NODELAY` fails with
  `EINVAL` once the client has reset the connection, and a client can reset right after the accept. A
  `SocketException` there closes the socket, which nothing else owns yet, raises
  `AcceptedConnectionDropped`, and accepts the next connection; any other exception closes the socket
  and escapes. Only the accept call itself sits inside the accept-error filters above. They once covered
  the set-up as well, so a set-up error that matched one was skipped without closing the socket, and one
  that matched none stopped the listener.
- **Running out of descriptors or buffers waits and retries (#1312).** `TooManyOpenSockets`
  (`EMFILE`/`ENFILE`, `WSAEMFILE`) and `NoBufferSpaceAvailable` (`ENOBUFS`, `WSAENOBUFS`) are transient:
  the endpoint is healthy again once connections close. Before #1312 they escaped, so a client that held
  enough connections open stopped the endpoint until the host restarted. Retrying at once would spin
  for as long as the exhaustion lasts, which is the known problem with retrying every accept error. So
  `AcceptAsync` waits and retries, on the schedule Go's `net/http` server uses: 5 ms, doubling with each
  consecutive failure, at most 1 s. The schedule belongs to one `AcceptAsync` call, so it starts over
  after every successful accept. The wait links the caller's token to the listener's disposal, so
  cancelling or disposing ends it at once, and the call then throws `OperationCanceledException` or
  `ObjectDisposedException` as it would have without the wait. Each wait raises `AcceptBackoff`, at most
  once a second per listener, with the number of waits it held back since the previous report, so
  sustained or flapping exhaustion cannot flood a trace.
- **Classification works from `SocketError` alone.** On Unix, .NET maps the native `errno` through a
  fixed table, discards it, and reports any value outside the table as the generic
  `SocketError.SocketError`. `ENOMEM` and Linux's `ENOSR` arrive that way, and so do `EPROTO` and `ENONET`,
  two of the pending network errors above. The value cannot tell them apart, so on Unix the generic value
  is backed off for a stream listener: that never spins while memory is short, and it costs a
  misclassified network error one short wait. Windows reports Winsock codes, each of which has its own `SocketError`, so there the generic
  value escapes. `TcpAcceptErrors` holds the classification and `TcpAcceptBackoff` the schedule and the
  report limit; an internal constructor replaces the accept so tests can fail it with errors a real
  socket cannot be made to report on demand.
- Every other accept error leaves the listening socket unable to accept, and escapes.

## Diagnostics

The diagnostics tests link the canonical test-only `build/TestSupport/EventSourceRecorder.cs`
with MSBuild `Compile`/`Link` (see `.claude/rules/testing.md`); it records
events and counter publication without adding a shipped dependency.

The driver reports through its own internal event source, named for the assembly:
`Assimalign.Cohesion.Connections.Tcp` (`Internal/EventSource/TcpConnectionEventSource.cs`), per the
repository EventSource convention (`.claude/rules/event-source.md`). Nothing about it is public: tools
enable it by name (`dotnet-trace collect --providers Assimalign.Cohesion.Connections.Tcp`,
`dotnet-counters monitor --counters Assimalign.Cohesion.Connections.Tcp`), and an application forwards
it into its logging with `Assimalign.Cohesion.Logging.EventSource`
(`AddEventSourceForwarding()` on the logger factory builder), where the source name becomes the log
category.

| Id | Event | Level | Payload |
|---|---|---|---|
| 1 | `ListenerBound` | Informational | `listenerId`, `protocol`, `endPoint` |
| 2 | `ListenerClosed` | Informational | `listenerId` |
| 3 | `ConnectionOpened` | Informational | `connectionId`, `listenerId` (empty when dialed), `protocol`, `localEndPoint`, `remoteEndPoint` |
| 4 | `ConnectionClosed` | Informational | `connectionId` |
| 5 | `ConnectionFinished` | Verbose | `connectionId` — the peer finished sending (end of stream) |
| 6 | `ConnectionPaused` | Verbose | `connectionId` — receiving paused under application back-pressure |
| 7 | `ConnectionResumed` | Verbose | `connectionId` |
| 8 | `ConnectionReset` | Verbose | `connectionId` |
| 9 | `ConnectionError` | Error | `connectionId`, `operation` (`receiving`/`sending`), `exceptionType`, `exceptionMessage` |
| 10 | `AcceptSkipped` | Verbose | `listenerId`, `socketError` (`ConnectionReset`/`ConnectionAborted`, and on Linux a pending network error): a queued connection that failed before the accept |
| 11 | `AcceptBackoff` | Warning | `listenerId`, `socketError`, `delayMilliseconds`, `unreportedBackoffs`: an accept failed and is retried after the delay. `socketError` names the cause: `TooManyOpenSockets` (out of descriptors), `NoBufferSpaceAvailable` (out of buffers), or, on Unix, `SocketError`, an `errno` .NET does not name, which is `ENOMEM`, `ENOSR`, `EPROTO` or `ENONET`; the message names no cause of its own. At most one per listener per second; `unreportedBackoffs` counts the waits held back since the previous report |
| 12 | `AcceptedConnectionDropped` | Verbose | `listenerId`, `socketError`: the listener closed a socket it had accepted because setting it up failed, typically because the client reset it right after the accept |

Counters: `current-connections`, `total-connections`, and `connections-per-second`.

Ordering and pairing are guaranteed, which is what keeps `current-connections` exact:

- `ConnectionOpened` is raised in the constructor **before** the pumps start or the watcher
  registers the socket, so no I/O event can precede it.
- `ConnectionClosed` is raised exactly once, from the receive loop or the direct socket's first
  shutdown, and before disposal completes. Abort can signal closure before the receive loop
  finishes. Disposal awaits both pumps before releasing its pool reference.
- Lifetimes use `Bound`/`Opened`/`Closed` names, not `Start`/`Stop`: a connection opens on the accept
  loop's flow and closes on the receive loop's, and EventSource's activity tracking would otherwise
  nest every connection under the previous one.

## AOT Posture

No reflection, no runtime code generation, no serialization. Sockets, `System.IO.Pipelines`, pooled
async socket-event args, and `System.Diagnostics.Tracing` counters — all from the shared framework.
`AllowUnsafeBlocks` is enabled for the pooled socket-IO fast paths. Fully NativeAOT/trim compatible
(`IsAotCompatible=true`).

## Non-Goals

- **No datagram or multiplexed shape.** UDP datagrams live in `Connections.Udp`; QUIC multiplexing in
  `Connections.Quic`. This driver is single-stream only.
- **No transport security of its own.** A TLS connection is produced by composing the Connections
  `Security` layer over a connection; `Capabilities.Security` stays `None` here.
- **No protocol branching on `ConnectionProtocol`.** It is for diagnostics and observability only.
- **No named-pipe support.** The Windows-native local IPC transport is the sibling
  `Connections.NamedPipes` driver; this driver's local IPC form is the Unix domain socket.

## Relationships

- **`Assimalign.Cohesion.Connections`** — the guided bases (`DuplexConnection`, `DuplexConnectionListener`,
  `DuplexConnectionFactory`), `ConnectionCapabilities` / `ConnectionProtocol`, the exception family, and
  `ListenerId`. Diagnostics are not taken from it: this driver owns its event source (see
  *Diagnostics*). Its pipe plumbing (`DuplexPipePair`,
  `PipeOptionsContext`, `PipeOptionsFactory`) is compiled into this driver from that
  library's `shared/` folder via `CohesionSharedSource` - internal here, and never part of
  the contracts assembly's public surface.
- **`Assimalign.Cohesion.Connections.NamedPipes`** — the sibling local-IPC driver; its named pipe is the
  Windows-native counterpart to this driver's Unix domain socket.
- **`Assimalign.Cohesion.Security`** — TLS as a connection layer composed over this driver.
- **`Assimalign.Cohesion.Http.Connections`** — the primary consumer, composing this listener via
  `UseHttp1/UseHttp2(IDuplexConnectionListener)` (HTTP-over-UDS is validated end-to-end by
  `HttpOverUnixDomainSocketTests`).

## Connection hierarchy

Byte-pipe APIs use `IDuplexConnection` and `DuplexConnection`, with duplex listener/factory bases.
Their public accept/connect results are interfaces. The generic listener base supplies `Id`,
`Connections`, and the shared accept core.
Every connection shares root lifecycle and features. Accepted connections stay in the live set
until their closed token fires; listener disposal never closes handed-out connections.
Only the code that accepted a connection reads or writes it.

## Exception message resources (#1467)

Exception text lives in `src/Properties/ErrorMessages.resx`. The shared MSBuild targets generate
an internal `ErrorMessages` accessor in the project's root namespace during CLI and CI builds;
its embedded resources are available under NativeAOT. Formatted messages use
`string.Format(CultureInfo.CurrentCulture, ...)`, preserving the existing text and arguments.
EventSource templates and payload handling keep their existing behavior.

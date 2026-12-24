# Database TCP composition design

## Listener composition

Both `Listen(Uri)` and `Listen(Uri, TlsServerOptions)` resolve the same TCP endpoint and
return the concrete server options instance. `DatabaseTcpEndpoint` uses `Uri.IdnHost`.
It maps `localhost` to IPv4 loopback, `0.0.0.0` to `IPAddress.Any` and `[::]` to
`IPAddress.IPv6Any`. The TCP listener uses the `IPv6Any` instance to enable dual mode.
It accepts IPv4 and IPv6 literals and refuses DNS names with `CK07101`. PostgreSQL resolves
names at this point (`pg_getaddrinfo_all` in `pqcomm.c`). Cohesion deliberately does not.
The URI must be absolute, with a host, an explicit positive port and no user information,
query or fragment.
For an OS-assigned port, supply a listener configured with port zero directly.

The TLS overload wraps the TCP listener with `UseTls` before assigning `Listener`.
A failed configuration leaves the previous listener in place. The connection library owns
certificate selection, client certificate validation and handshake limits. Accepting its
`TlsServerOptions` directly keeps those policies in one place. The database layer neither
selects an ALPN protocol nor edits the options. Without a certificate source the listener
could bind but every handshake would fail. `Listen` therefore refuses the configuration
with `CK07104` unless `AuthenticationOptions` supplies `ServerCertificate`,
`ServerCertificateContext` or `ServerCertificateSelectionCallback`.

`HandshakeTimeout` and `MaxConcurrentHandshakes` bound TLS negotiation. The server counts a
connection towards `MaxSessions` and starts `AuthenticationTimeout` only after the handshake.
A failed handshake closes only its own connection and creates no session. The
`Assimalign.Cohesion.Connections` event source reports it as `UpgradeFailed`.
The listener exposes its IP endpoint through the TLS layer, so non-loopback addresses still
require an explicit database authenticator. The authenticator receives no client certificate.
A TLS connection closes both directions together: completing its output also ends its input.
When a read returns end of input between frames, the session reports `PeerClosed`. If TCP
closure cancels that read first, it reports `TransportFailed`. Neither outcome is a
session fault.

The server owns the listener through shutdown. Hosted startup rolls back a successful bind
if a second listener tries to use the same address.

## Shared server options and TCP composition (#1391, D7 B)

The five sealed model server-options types derive from root DatabaseServerOptions. The base owns
Listener, Authenticator, MaxSessions, AuthenticationTimeout, IdleTimeout and ShutdownDrainTimeout.
Defaults are 100 sessions, ten seconds for authentication, thirty minutes idle and thirty
seconds for shutdown. Each model sets `TerminalDrainLinger` to two seconds by default.
Server creation takes a snapshot and validates the settings before binding.

Missing listeners, invalid session limits and invalid timers identify the model, engine
and option with `CK08001`, `CK08002` and `CK08003` respectively. Documents accepts zero
authentication and idle timeouts. Blob requires positive values. Both accept
`InfiniteTimeSpan`. Shutdown and linger limits must be positive and finite, at most
4,294,967,294 milliseconds. Configuration errors have no SQLSTATE.

## Framework membership validation

`App.Database` exposes `Database.Tcp` and `Connections.Security` in its reference pack so
an SDK application can call both overloads and construct `TlsServerOptions`. The runtime
pack supplies `Connections.Tcp` privately. The listener API uses no driver-specific types.
The engines depend only on the generic connection contracts.

The framework check reads public, private and analyzer groups in declaration order.
Each group contains one kind of item. The check enforces an unconditional, unique list
with the public umbrella first, dependency closure and visibility of public dependencies.

## Delivery and acceptance (#1391)

The Linux NativeAOT sample checks the database handshake and Ping on all five models over
plain TCP and TLS. It also checks explicit listeners with platform endpoint assignments.
The SDK fixture checks compiler inputs and exercises plain TCP on KeyValuePair, Graph and
Blob and TLS on Documents.

## Native function dispatch canary

After the five-model handshake/Ping checks, the TCP NativeAOT sample registers a typed delegate
and a protected-core key-value function on an engine builder. A real TCP connection invokes both
through parameterized CALL over the existing Execute/result frames and checks each Int64 result
and its metadata. This covers application callback dispatch in a trimmed native server without
adding a wire message, protocol version or project reference.

# Assimalign.Cohesion.Database.Client — Design

`DatabaseConnectionSettings.Parse` trims the key and value of each pair, including
`Database`, before validation. An empty or whitespace-only value fails. The typed
`DatabaseConnectionSettings.For` and `DatabaseClient.Create` validate the supplied
string verbatim with the shared `Database.Types/shared/DatabaseNames` rule.
Settings remain mutable. Each `RentAsync` validates a snapshot before reusing a
session or dialing. A newly invalid name gives `DatabaseClientException` with
`ProtocolErrorCode.DatabaseNotFound` and the shared rule sentence. A new connector
uses that same snapshot for startup.

## Engine dependency guard

COHDBCLIENT001 checks every project whose project name or evaluated AssemblyName is the shared
Database.Client or matches Database.*.Client, case-insensitively with exact suffix boundaries.
Only complete tests/examples/samples/fixtures segments below CohesionRepositoryDirectory exempt
harnesses; checkout ancestors and exemption properties do not. Embedded is outside scope.

Before ResolveAssemblyReferences and CoreCompile the guard rejects all evaluated engine
ProjectReference items, including name-only/private, transitive and ReferenceOutputAssembly=false
references. After ResolveAssemblyReferences, GetAssemblyIdentity checks each existing ReferencePath
asset's actual simple name, so packages, framework members, HintPath and renamed DLLs receive the
same rule. Both this guard and the canary's closure check filter missing design-time outputs before
identity inspection. A third layer rejects
forbidden CohesionSharedSource identities before expansion and Compile inputs under engine project
directories after shared-source expansion and before CoreCompile, regardless of Link metadata.
All three layers reject model roots and Catalog/Storage/Security/Tcp implementation families (including
retired identities), plus Database root and shared Storage/Transactions/Indexing/Memory/Embedded/Hosting.
Shared Types/Execution/Language/Protocol/Security and model Protocol contracts are independently named.
The implementation uses Framework MSBuild-compatible path normalization and has no opt-out.

## Contract-only dependencies

Direct references are Database.Protocol, Database.Types and Connections. Wire contracts live in each model Protocol assembly, shared by client and engine. This client has no engine, area-root, storage, transaction, indexing, model parser or schema reference. Cache.Client remains an empty placeholder. Engine-free trimming and NativeAOT coverage lives in Database.Client/samples/Assimalign.Cohesion.Database.Client.AotSample. The resource-database workflow publishes and runs it in the NativeAOT job, rejects IL2xxx/IL3xxx warnings, and executes its pre-trim compiler-closure guard during publish.

The NativeAOT canary also runs a real twenty-path graph exchange against an in-memory wire peer
(#1539). It exercises bounded frame batching, callback-scoped borrowed pooled reads, the span path encoder and
the typed client's single-decode channel after trimming, retaining a path across later reads.

## Client exception ownership

`DatabaseClientException` is a sealed leaf deriving directly from `System.Exception` (#1264). It preserves constructors, wire codes, inner exception and connection-usability behavior. Its locally declared Diagnostics is never null: explicit diagnostics are defensively copied into a read-only snapshot, stably ordered by offset with unlocated entries last. SQL and Graph wrappers copy from DatabaseClientException or their own nested client exception. Documents retains its explicit diagnostics parameter and returns an empty collection when none was supplied. Engine-side DatabaseException remains in the area root; catching it intentionally no longer catches remote client failures.

The shared client owns transport dialing, startup/authentication, framing, pooling,
and connection health. Model clients own request encoding, response validation, and
result materialization. The shared client references no model package and imposes
no result shape.

## Family boundary

Clients depend on shared mechanism and their own model's wire codecs:

```mermaid
flowchart LR
    SqlClient["Database.Sql.Client"] --> Client["Database.Client"]
    SqlClient --> Sql["Database.Sql.Protocol"]
    KvClient["Database.KeyValuePair.Client"] --> Client
    KvClient --> Kv["Database.KeyValuePair.Protocol"]
    BlobClient["Database.Blob.Client"] --> Client
    BlobClient --> Blob["Database.Blob.Protocol"]
    Client --> Protocol["Database.Protocol"]
    Sql --> Protocol
    Kv --> Protocol
    Blob --> Protocol
```

| Package | Responsibility |
| --- | --- |
| Database.Client | Dial, handshake, bounded pooling, framed exchange lifetime |
| Database.Protocol | Framing, shared messages, immutable family binding |
| Database.Sql.Client | SQL parameter encoding, decoding, and materialization |
| Database.KeyValuePair.Client | Key-value encoding, decoding, and materialization |
| Database.Blob.Client | Blob transfer validation, acknowledgements, and typed metadata responses |
| Model packages | Model identifiers and payload codecs |

`DatabaseClientOptions.Family` is mandatory. The pool captures the exact immutable
`ProtocolMessageFamily` instance before dialing. Every connection uses a
`ProtocolChannel` bound to that family throughout its lifetime. A
`DatabaseProtocolExchange<TResult>` takes its required family in its protected
constructor and consumes one exchange through the channel reader and writer. A
different family instance is rejected before execution, including a family that
reuses the same identifier bytes.

The materialized operation returns only after consuming the complete response and
must not retain or dispose the borrowed reader/writer. SQL and Key-Value materialize;
Blob uploads transfer bounded chunks from caller-owned streams. Downloads use the
shared streaming exchange described below. Model payloads, result shapes, and
acknowledgement rules remain owned by their model packages.

## Lifecycle and errors

Creation performs no I/O. Rent opens or reuses an authenticated session.
Disposing a healthy rental returns it to an idle stack; `MaxPoolSize` bounds
rentals and exhausted rents wait. Disposing the client closes idle connections;
outstanding rentals close when returned. Closure sends best-effort `Terminate`.

Shutdown publishes an interlocked disposed flag and cancels linked semaphore waits, which
surface `ObjectDisposedException` without waiting for outstanding rentals. A pool lock coordinates
semaphore entry/release/disposal and idle-stack changes. Return rechecks shutdown after pushing
and removes and closes its connector if shutdown won, including from the synchronous
`ConnectionReturned` event. Neither event listeners nor I/O run under the pool lock. A dial that
finishes after shutdown closes its connector instead of creating a lease.
Shutdown joins admitted semaphore waits before disposing the semaphore: token cancellation
unlinks waiters asynchronously, so cancellation alone is insufficient to make disposal safe.

The pool does not infer connection health from an error code. On failure, the
exchange's completion evidence certifies that it consumed the entire response and
left the server session ready for another request. The base owns that evidence: its
internal run entry clears it before every run, and a leaf records it with the
protected `MarkResponseComplete` before it throws. An exchange that supplies no
evidence is discarded after failure. Successful return already guarantees a complete
response, so a successful exchange never marks anything. Framing violations,
transport failure, and an unfinished response invalidate the connection.
An exchange cancellation also aborts its already unusable transport immediately, before lease
disposal, so a server blocked delivering a response can unwind and release its resources.
The transport uses its standard abort reason, keeping the caller cancellation local rather than
propagating its token through an in-memory peer pipe. The original cancellation remains the
outcome if a custom transport abort throws; that cleanup
failure is retained in exception data. Every model using DatabaseConnector shares this rule.
The broken lease rejects reuse, and pool return discards its connector and releases the slot.

SQL, Key-Value and Graph mark the evidence only after decoding a terminal response.
Before the base owned the reset, each of the three cleared it by hand at the start of
its exchange. Key-Value and Graph exchanges currently certify `ParseFailure` and
`ExecutionFailure` only before result frames, then throw the unchanged
`DatabaseClientException`. SQL also certifies ExecutionFailure after partial result frames
(#1651): Error ends that statement and the SQL exchange discards its partial rows.
ParseFailure after result frames still fails to certify completion. This knowledge belongs
to the statement exchange, not to a pool-wide list of safe codes; the shared pool continues
to use only exchange evidence.
Blob failures do not certify completion: a transfer can leave unread frames even
when its error code is `ExecutionFailure`. Wire codes and messages reach callers
unchanged, independently of the health decision.

Between exchanges the server can end a session after an idle timeout or a graceful stop.
The pool checks each idle connection it takes off the stack. A closed transport, a canceled
`ConnectionClosed` token, pending input, EOF or a failed input check means the session has ended.
The pool closes it and tries the next idle connection or dials. The check sends nothing.
Rent-time pings remain future work.

A caller holding a lease can still read the server's reason once, even on a closed transport.
Materialized and streaming requests make the same check before writing. The lease admits one
operation at a time and releases its lock before I/O. The check leaves both input positions
unchanged so the frame reader can consume the terminal response. The connector then closes on
return. Unexpected or malformed frames give `ProtocolViolation`. EOF alone gives `Internal`.

Handshake rejections preserve their wire code in `DatabaseClientException`.
A server can send a rejection and close while the client writes a handshake or request frame.
After a failed write the connector skips partial results to find the terminal `Error` and any
preceding `Diagnostics`. The whole read has a five-second deadline. Caller cancellation ends it
sooner. The caller gets the server's code, message and diagnostics in `DatabaseClientException`.
Without a reason the caller gets `Internal` with the write failure inside. A failure of the
exchange's own work, such as an `IOException` of an upload's source stream, starts no such read:
the server is still waiting for the rest of the request. `ConnectionOpenFailed` or
`ConnectionBroken` reports the resulting code. A transport failure emits no `ExchangeFailed`.

A failed dial is a `DatabaseClientException` too (owner decision 39 of 2026-10-07).
The internal `DatabaseConnector.OpenAsync` dials through the connection factory and
catches its failure: a refused or unreachable endpoint (`SocketException`), an
`IOException`, a TLS handshake failure (`AuthenticationException` from the TLS layer),
a connect timeout. It throws `DatabaseClientException` with
`ProtocolErrorCode.ConnectionFailure`, a message that names the endpoint
(`Failed to connect to 127.0.0.1:5740: …`; a connection-string or resource-URI endpoint,
a `DnsEndPoint`, reads `host:port`, with an IPv6 literal in brackets, not the
`Unspecified/host:port` of its own text) and the factory's exception as
`InnerException`. `ConnectionFailure` is the taxonomy's one client-local code; no
server sends it (Protocol `DESIGN.md`), and the client holds peers to that: an error
frame that carries it, in the handshake or in an exchange, is a `ProtocolViolation`
that breaks the connection, so the code means a failed dial and nothing else (a
malformed handshake error frame is a `ProtocolViolation` too). The catch is broad on
purpose: `IDuplexConnectionFactory` is an open seam, and each transport throws its own types.
Three exceptions pass through unchanged: `OperationCanceledException` when the caller's
token is canceled, `ObjectDisposedException`, and `OutOfMemoryException`. Any other
failure the transport reports once the caller's token is canceled (a socket the
cancellation aborted, say) is the caller's cancellation as well: an
`OperationCanceledException` for the caller's token with the failure inside. A
cancellation the caller did not request is the transport's own timeout (the TLS layer
cancels a handshake that outlives `TlsClientOptions.HandshakeTimeout`), so it is wrapped
like any other dial failure, with a message that says the attempt timed out.
`RentAsync` then releases the pool slot, so an unreachable endpoint never exhausts the
pool. The model clients
translate this exception as they translate a handshake rejection: SQL and Key-Value map
the code to their `ConnectionFailure` kind, and Graph and Blob keep the code.

A transport break during the handshake without a rejection gives `Internal`, with the transport
exception inside when there is one. A clean EOF while awaiting a frame gives "The server closed
the connection during the startup handshake before sending the expected response." A reset gives
the transport's error. The TCP transport completes the connection's input with the raw
`SocketException` of a reset, and a `SocketException` is not an `IOException`, so the
handshake and the exchanges translate `IOException`, `SocketException`,
`ConnectionAbortedException` and `ConnectionResetException` alike. No transport
exception leaves `RentAsync` or `ExecuteAsync` raw. Whether a handshake-phase break
should report `ConnectionFailure` remains an owner question.

```mermaid
flowchart TD
    Rent["RentAsync"] --> Dial["IDuplexConnectionFactory.ConnectAsync"]
    Dial -->|connected| Handshake["startup, authenticate, ready"]
    Dial -->|"caller's token canceled"| Canceled["OperationCanceledException for the caller's token, any transport failure inside"]
    Dial -->|ObjectDisposedException| Disposed["ObjectDisposedException, unchanged"]
    Dial -->|"any other failure, a transport timeout included"| Wrapped["DatabaseClientException: ConnectionFailure, endpoint, inner exception"]
    Handshake -->|"transport closed or reset"| Broken["DatabaseClientException: Internal, transport exception inside"]
    Handshake -->|"error frame with ConnectionFailure, or malformed"| Violation["DatabaseClientException: ProtocolViolation"]
    Handshake -->|error frame| Rejected["DatabaseClientException: the server's code"]
    Handshake -->|ready| Rented["DatabaseConnection"]
```

The shape is Npgsql's connector open path (`npgsql/npgsql` at `9c472445`).
`NpgsqlConnector.ConnectAsync` catches every failure of a connect attempt
(`src/Npgsql/Internal/NpgsqlConnector.cs:1362`), rethrows the caller's cancellation
first (`:1373`), turns any other cancellation into a `TimeoutException` (`:1375-1376`)
and throws `new NpgsqlException($"Failed to connect to {endpoint}", e)` (`:1383`). Its
TLS negotiation wraps every failure but a cancellation in
`NpgsqlException("Exception while performing SSL handshake", e)` (`:1194-1196`), and
`NpgsqlException.IsTransient` reads the inner `IOException`, `SocketException` or
`TimeoutException` (`src/Npgsql/NpgsqlException.cs:45-46`). Two differences, both
keeping the original exception: Npgsql replaces a transport's cancellation with a new
`TimeoutException`, and its `ThrowIfCancellationRequested` drops the transport failure
it found after the caller canceled, while this client keeps each as the inner
exception.

A lease serializes exchange admission and disposal under its own lock. It releases that lock
before cancellation callbacks, frame I/O or pool return; return joins the admitted exchange
before the connector can enter another lease. Cancellation callback failures cannot skip the
join or release of the pool slot. No pool lock is acquired under the lease lock.

Only one exchange may use a connection at a time. An overlapping exchange is rejected
before it writes any frames. Disposing a connection cancels and joins its current
operation before returning the rental, so an active exchange cannot enter the idle
pool. Disposal and failure release each rental exactly once.

`DatabaseConnection.AbortAsync` explicitly discards a rental when a model cannot
reset its application-level session state. It marks the connection unusable before
cancelling/joining any active exchange and disposing the rental, so the pool closes
its transport instead of reusing the session. This is non-cancellable; abort on an already-returned
lease joins the same return task as repeated disposal, without touching the connector. It makes no claim about whether the server completed an
unacknowledged command; transaction outcome and reconciliation remain model concerns.

### Transaction reset (#1540)

The connector recognizes SQL, Graph and Documents requests 64 and 68 by family.
It drains Ready after completion and after a statement error, including for application
exchanges that use the one-argument constructor. An exchange can also request status
explicitly. Blob and Key-Value use the same identifier range for their own exchanges.
The rollback reply and Ready drain each have a five-second bound. A missing or invalid
status discards the connector. The client infers no state from statement text.
After a complete result or statement error, status is read with a bounded five-second internal
token; caller cancellation in that window does not turn an acknowledged COMMIT into cancellation.
Ping and other exchanges retain their existing completion contract. Documents Command drains
status because CRUD failures can fault an explicit transaction. The original
statement exception survives a failure reading its status, and the connector is discarded.
After a successful completion, a postamble failure still raises its existing protocol, transport
or cleanup exception and discards the connector. It never retries the acknowledged statement or
claims that committed work was rolled back.

## Streaming exchange and ownership

`DatabaseStreamingExchange` takes the exact `Family` in its protected constructor
and implements two protected cores: an `OpenCoreAsync` phase that writes the request
and validates startup metadata, and a `CopyToCoreAsync` phase that copies content
into a borrowed destination and verifies the terminal response. Their entry points
are internal, so only the shared client runs the phases, in that order.
The shared client owns the asynchronous producer, bounded handoff, cancellation,
read stream, and connection lifetime. The model owns framing semantics, metadata,
counts, and acknowledgements; it never owns the handoff queue or producer task.
Startup failures reach the opening call. After startup, failures reach stream reads.
Streaming frame adapters normalize completed transport pipes that report
`InvalidOperationException` into transport failures. This normalization is confined
to streaming frame I/O; materialized SQL and Key-Value exchanges retain their
existing transport exception behavior, and caller stream exceptions are unchanged.

There are two deliberate ownership forms. `DatabaseConnection.ExecuteStreamingAsync`
retains the caller-owned lease and preserves that rental after verified completion and
stream disposal, allowing another operation on the same typed connection. A failed
or abandoned transfer invalidates and returns that rental immediately.
`DatabaseClient.ExecuteStreamingAsync` rents on the caller's behalf; its returned
stream owns that rental until disposal or failure. It rejects an exchange of another
family before it rents, so a wrong exchange dials nothing. Verified EOF alone does
not return a client-owned stream's healthy rental: the caller must dispose the stream.
These forms serve the Blob and Graph connection APIs and model clients that expose a
download directly from their pooled client.

The destination copies content into chunks no larger than 65,536 bytes and writes
them through a single-slot bounded queue. Backpressure stops the producer when the
consumer's current chunk and queued chunk have not advanced. Content memory stays
bounded by those chunks, a pending destination chunk, and model/transport buffers,
independent of transfer length. The producer must finish validating the terminal
response before the stream can report EOF. A recorded failure is sticky: it takes
precedence over buffered content and subsequent reads keep reporting it.

The opening token remains active throughout the transfer. Canceling any asynchronous
read cancels the whole producer, including a destination write blocked on a full
queue. Early synchronous or asynchronous stream disposal cancels and joins the
producer and closes the unfinished connection; completed stream disposal preserves
connection health. Disposal suppresses recorded transfer errors because reads carry
those errors. Streams are read-only and sequential, reject overlapping reads, and
do not support length or seeking.

The lifecycle below distinguishes verified completion from release of the rental.
For a caller-owned connection, healthy stream disposal retains the rental until
connection disposal; for a client-owned stream, it returns the rental to the pool.

```mermaid
stateDiagram-v2
    [*] --> Opening: reserve connection
    Opening --> Streaming: validate startup
    Opening --> Broken: failure or cancellation
    Streaming --> Completed: verify terminal response
    Streaming --> Broken: failure, cancellation, or early disposal
    Completed --> Retained: dispose stream with caller-owned connection
    Completed --> Returned: dispose client-owned stream
    Retained --> Returned: dispose connection
    Broken --> Closed: join producer and return broken rental
    Returned --> [*]
    Closed --> [*]
```

The completion signal serves SQL, Key-Value, Graph, Blob, and future exchanges with
their own terminal semantics. The streaming contract and its two ownership forms serve
Blob's downloads, Graph's path streams and test-level model consumers; a future
Documents client implements only its startup and content protocol. No Blob-specific
type enters the shared contract, and those clients need not copy Blob's former
lifetime machinery.

## Diagnostics

The client core reports through one internal event source named for its assembly,
`Assimalign.Cohesion.Database.Client` (`src/Internal/EventSource/DatabaseClientEventSource.cs`).
Every model client runs on `DatabaseClient`, so one source covers the connections of all of them;
each model client's own source reports its commands. The pool's per-rental events carry the `Pool`
keyword (`0x1`).

| Id | Event | Level | Keyword | Payload | Written by |
| --- | --- | --- | --- | --- | --- |
| 1 | `ConnectionOpened` | Informational | — | `database`, `endPoint` (as the dial failure names it), `serverVersion`, `durationMilliseconds` (dial and handshake) | `OpenAsync`, once the ready frame arrives |
| 2 | `ConnectionOpenFailed` | Error | — | `database`, `endPoint`, `code`, `exceptionMessage`, `durationMilliseconds` | `OpenAsync`: a failed dial (`ConnectionFailure`), a handshake rejection (the server's code), a protocol violation, a transport break (`Internal`) |
| 3 | `ConnectionClosed` | Informational | — | `database`, `endPoint` | the first `CloseAsync` of a connection that opened |
| 4 | `ConnectionBroken` | Warning | — | `database`, `code`, `exceptionMessage` | `MarkBroken` on an open connection: a protocol or transport failure during an exchange |
| 5 | `ConnectionRented` | Verbose | `Pool` | `database`, `reused`, `waitedMilliseconds` (the wait for a pool slot; a new connection's dial is event 1's duration) | `RentAsync` |
| 6 | `ConnectionReturned` | Verbose | `Pool` | `database`, `pooled` (false when the connection closes instead) | `ReturnAsync` |
| 7 | `ExchangeFailed` | Verbose | — | `database`, `code`, `exceptionType` (never the message, see below) | `ExecuteAsync`, for every coded failure of an exchange: a server error, or a client-detected one, including one that leaves the response incomplete. When the response was incomplete the connection does not survive, and this Verbose event is the only record of the loss; it is not reported as `ConnectionBroken`. The model client's own failure event is the operator-facing record |
| 8 | `DownloadReleaseFailed` | Warning | — | `database`, `exceptionType`, `exceptionMessage` | the download stream, when returning a failed download's rental fails (swallowed: the download's own failure stays the caller's) |

A failure during the open is `ConnectionOpenFailed` only: a connection that never opened is not
broken. It is captured by an exception filter that declines it, so it reaches the caller unchanged,
and written from the open's `finally` once the throwing call unwound. Endpoints and database names
are written; connection strings, credentials and statement text never are.

**The failure rule** (the area's, `docs/resources/Database/DESIGN.md`, "Diagnostics"). A
statement-level server error can quote user data the core cannot recognize: the key-value server
names a conflicting key in hexadecimal, the Blob server names a missing or existing blob, and a
parse error can quote a fragment of the statement. `ExchangeFailed` therefore writes the failure's
code and exception type only, as every model client's failure event does. The lifecycle failures
keep their message: a failed open's (the dial's names the endpoint, a handshake rejection is the
server's refusal of the startup), a broken connection's (a transport or protocol fault's text) and
a failed release's.

Counters, created on the first enable command: `current-connections` (a connection that opened, +1
in `OpenAsync`, −1 in its first `CloseAsync` behind an `Interlocked.Exchange` flag, because
`_isClosed` is checked and set without synchronization), `current-rented-connections` (+1 when
a new lease is created, −1 when `DisposeAsync` ends that lease), `connections-opened-per-second`
and `total-connection-failures` (failed opens). The backing fields are updated whether or not anyone
listens, so a tool that attaches late reads exact values. Timestamps are taken only while a listener
takes the source (the pool wait only under `Pool`).

`DatabaseClientEventSourceTests` checks the name, the strict manifest, a loopback client against a
real SQL server (open, rent, return, re-rent, a failing statement, close: each event once, in order,
and both gauges back where they started), a dial to a dead endpoint, a refused authentication, a
protocol violation mid-exchange, a refused download over a transport whose disposal throws (event 8
once, from the stream's swallowing catch, and event 7 with its code and type and no server message), and the four
counters.

## Settings and compatibility

Connection strings carry database, principal, password, endpoint, and pool size. Drivers are
typed `IDuplexConnectionFactory` options, composed statically. Typed endpoints also
support in-memory transports. The endpoint selects the model; startup carries no
model discriminator.

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication. Direct SQL callers import `Database.Sql.Client` and bind
`SqlProtocol.Family`, or use the existing typed client. `DatabaseClientResult`
and `DatabaseClientColumn` now live in the SQL client's namespace. New model
clients derive from the exchange bases using their model's exact family.

No reflection, code generation, driver discovery, model parser, or model result
policy is required. The streaming path adds no dependencies or shipped-library
`InternalsVisibleTo` grants and remains compatible with `net11.0` and NativeAOT.
TLS belongs to the connection factory. For a server configured with
`server.Listen(endpoint, tlsOptions)`, use `new TcpConnectionFactory().UseTls(clientOptions)`
and set `clientOptions.AuthenticationOptions.TargetHost` to the server certificate's name.

### Login with a password

With `DatabaseConnectionSettings.Password`, every connection of the pool logs in with
[SCRAM-SHA-256](../../Assimalign.Cohesion.Database.Protocol/docs/DESIGN.md#login-methods). What the
client does depends on the first challenge of the server:

| Challenge | With a password | Without one |
| --- | --- | --- |
| Empty | `AuthenticationFailed` | Answers without evidence |
| Has `scram-sha-256` | Proves the password | `application` when it is there, or `AuthenticationFailed` |
| Has only other methods | `AuthenticationFailed` | `application` when it is there, or `AuthenticationFailed` |

- **A client with a password never logs in without it.** A false server could ask for nothing and
  would then get the client's requests. The settings for a server without passwords therefore have
  none.
- **The server proves itself too.** Only a server that has the keys of the password can write the
  last message. A wrong one is `AuthenticationFailed`, and the client has sent no request yet.
- **All connections share one slow calculation.** `PasswordKeyCache` keeps the key for the salt and
  the rounds that the server sent. When they change, it calculates again. A caller that stops
  waiting leaves the calculation to the next login.
- **A value in a connection string can stand in quotes.** `Password="a;b"` has a semicolon in it,
  and a doubled quote stands for one.
- **No message shows a password.** A malformed connection string names the number of the part and
  not its text. The debugger does not show the property.


## Concrete types (concrete-types plan, phase 5, #1261)

The client core exposes the following concrete types.

| Type | Shape | Was |
|---|---|---|
| `DatabaseClient` | sealed; `Create(DatabaseClientOptions)` over a private constructor | the static `DatabaseClient` factory, `IDatabaseClient` and the internal `DefaultDatabaseClient` |
| `DatabaseConnection` | sealed; internal constructor | `IDatabaseConnection` and the internal `PooledDatabaseConnection` |
| `DatabaseProtocolExchange<TResult>` | abstract; protected constructor | `IDatabaseProtocolExchange<TResult>` |
| `DatabaseStreamingExchange` | abstract; protected constructor | `IDatabaseStreamingExchange` |

- **Why the two exchange bases are abstract.** They are inverted seams (`database-area.md`, rule
  2): Database.Client runs them, and the model clients, their tests and applications implement
  them. The protocol exchange is a variant set as well (the Sql, Key-Value, Graph and Blob
  exchanges and the download stream's carrier), and so is the streaming exchange (Blob's download
  and Graph's path stream). Their leaves live in other shipped assemblies, so the constructors
  are protected (rule 3), and both carry the deviation marker.
- **What the bases own.** The family is a constructor argument behind a non-virtual getter (rule
  6). The protocol exchange owns the completion evidence: an internal getter the connection reads,
  cleared by the internal run entry before every run, and set by the leaf through the protected
  `MarkResponseComplete`. That replaces the interface's default member and the hand-written resets
  of the Sql, Key-Value and Graph exchanges (and Graph's test exchange).
  `DatabaseExchangeHealthTests.ExecuteAsync_ReusedExchangeWithoutNewEvidence_ShouldDiscardSession`
  pins the reset: it fails when the entry stops clearing the evidence.
- **Internal entry points (owner decision 36, 2026-10-07).** The run entries (`ExecuteAsync`, `OpenAsync`, `CopyToAsync`) are
  internal over protected abstract cores. Only a connection runs an exchange, so no public entry
  exists that runs one over another reader and writer, for the same reason the engine worker has
  no public release.
- **No generic virtual method.** `DatabaseConnection.ExecuteAsync<TResult>` was a generic
  interface call, which NativeAOT never devirtualizes; it is a non-virtual generic method on the
  sealed connection (rule 5).
- **`DatabaseConnector.OpenAsync` is internal (owner decision 37, 2026-10-07).** The client opens every connection before its
  first rental, and nothing else called it. Public, it reopened a broken connection by dialing a
  second transport over the first without releasing it.
- **Streaming starts on the client.** `DatabaseClient.ExecuteStreamingAsync` is
  an instance member, and it rejects an exchange of another family before it rents
  (`DatabaseStreamingExchangeTests.ExecuteStreamingAsync_DifferentFamily_ShouldRejectBeforeRenting`);
  the extension rented first (dialing when no connection was idle) and then returned the rental.
- **What changed for a caller.** The interface names become the sealed types, so a caller that
  mocked a client through its interface uses an in-process engine behind a loopback server
  instead, as these tests do. An exchange passes its family to the base constructor, overrides
  `ExecuteCoreAsync` (or `OpenCoreAsync` and `CopyToCoreAsync`), and calls
  `MarkResponseComplete()` where it used to set `IsResponseComplete`.
- **Each returned `DatabaseConnection` is a lease (#1313).** The idle pool holds internal
  `DatabaseConnector` instances with their transport, frame reader/writer, handshake agreement
  and health. Every rent creates a new public lease with its own final disposed flag and active
  exchange state. A stale lease rejects operations and metadata access; `IsOpen` is the one
  state/metadata member that does not throw and reports `false` after disposal, following the .NET
  disposed-state convention. Repeated disposal and abort await its original return without touching the
  connector. Reuse is observed by the server session id or the `ConnectionRented.reused` event,
  never by public object identity. This lands independently of P8 (#1264).
- **Dial failures are wrapped (resolved).** The P5 review found that `RentAsync` wrapped
  handshake failures in `DatabaseClientException` while a transport dial failure (a
  `SocketException` from `TcpConnectionFactory`) reached the caller unchanged, through each
  model's `ConnectAsync` as well. Owner decision 39
  of 2026-10-07 wraps it with `ProtocolErrorCode.ConnectionFailure` ("Lifecycle and errors",
  above); the XML documentation of `RentAsync` and the four `ConnectAsync` members says so.
  `DatabaseClientDialFailureTests` pins the refused TCP dial (and that the slot is released),
  five transport exception types, the TLS layer's handshake timeout and alert, the
  unwrapped caller cancellation and `ObjectDisposedException`, a transport failure after the
  caller canceled, and the `host:port` naming of a connection-string endpoint; each model
  client's `…ClientDialFailureTests` pins the refused dial and the canceled dial. The
  decision's review closed the neighboring gap a peer reset left open, a raw
  `SocketException` from the handshake: `DatabaseClientHandshakeFailureTests` pins the reset
  (`Internal` with the socket error inside, the slot released), a handshake or exchange error
  frame that carries the client-local code, and a malformed handshake error frame (each a
  `ProtocolViolation`), and `SqlClientDialFailureTests` pins the reset's chain through
  `SqlClient.ConnectAsync`.

## Duplex transport composition

`ConnectionFactory` accepts `IDuplexConnectionFactory`. The shared client reads and writes
framed bytes through the returned `IDuplexConnection`; the common `IConnection` root carries
identity, features and lifecycle only. TCP, InMemory and TLS-layered duplex factories satisfy
this contract. The pool owns each established connection and disposes it when discarded or
when the pool closes; transport disposal has signaled `ConnectionClosed` before it completes.

## Statement diagnostics

When a statement has warnings or errors, SQL and Graph send one bounded Diagnostics
frame immediately before Error, ResultComplete, CopyComplete or PathsComplete.
Blob and Key-Value send Diagnostics before coded failures. Documents carries its
statement diagnostics in Failure. A coded handshake refusal uses Diagnostics before
Error. Error carries the protocol category and plain detail. Clients preserve model
codes, severity, message and source locations in the diagnostic collection.

DatabaseConnection.ServerVersion and Capabilities expose the agreement.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Server-reported transaction reset (#1540)

The exact two-byte statement Ready carries transaction I/T/E plus retained state 0/1.
SQL reports currval/lastval entries and settings different from their initial reset values;
Graph/Documents report zero. ProtocolMessageFamily declares the reset statement (SQL: DISCARD ALL),
which the client uses to clear retained state. Pool return rolls back an open transaction,
reads its Ready, and resets only when that Ready still reports retained state. An already clean
Idle return sends nothing and allocates no reset timer. A user DISCARD avoids another reset.
Reuse requires Idle and zero retained state after cleanup. Reset failure or timeout closes the
connector. Scripted peers and live InMemory/TCP stream counters cover idle, SELECT, open transaction,
nextval and user-discarded leases, including waiters in a one-slot pool. No model reference,
public bridge, new message identifier or capability is introduced.

The shared client drains statement status before returning to the caller. Cleanup runs
outside the pool lock. The rollback reply and its Ready drain each have a five-second
bound. A missing or invalid status discards the connector.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.

## Explicit pool-reset construction

The private rollback exchange and its failure-test exchange use explicit constructors. The family and statement status setting still reach the exchange base at construction, and the test retains the same failure instance. Pool-reset timing, completion evidence, cancellation and connection-reuse rules are unchanged. Private names follow the field convention without changing endpoint or transport text.


## Debugger inspection (#1470)

Eligible concrete source types use private nested debugger views of reviewed public/protected
state; existing inherited display/proxy pairs are reused. See the shared
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).
Lease getters that take locks or enforce disposal, delegated stream state and transport callbacks are omitted. Stored connection metadata is exposed without I/O or exchange activity.
Runtime APIs, methods, allocation budgets, persistent formats and wire behavior are unchanged.


## Function exchange canary

The client-only NativeAOT sample exercises `KeyValueConnection.InvokeFunctionAsync` against an
in-memory protocol peer for an Int64 value, NULL, and binary data. It verifies parameterized CALL
text, typed component encoding, result headers and materialized values through the existing
Execute/result frames. The pre-trim reference-closure guard still excludes engine, parser,
storage and transaction assemblies; the canary gains no engine reference.

## Lease cancellation completion

A return that wins before exchange cleanup publishes an operation-local cancellation-completion
marker under the lease lock, then starts and joins `CancelAsync` outside that lock. Exchange
cleanup claims the source under the same lock and awaits any published marker before disposing
it. If cleanup claims the source first, return only joins exchange completion and never starts a
later cancellation. The active-exchange guard remains set until source disposal completes.

This prevents source disposal from removing callbacks whose cancellation dispatch is already
queued. Linked-source disposal can also join a caller's cancellation callback; it remains outside
the lease lock so callbacks may inspect the lease. Cancellation callback failures are reported by
disposal or abort after exchange completion and pool-slot release; they do not replace the
exchange's original result or cancellation exception. Repeated return still joins one task.

The dispatch-gated regression stops the cancellation work item at captured-context entry and
releases the exchange through an inline continuation chain. Cleanup must remain pending until
the dispatch gate opens, the inspection callback must run once, and a later rental must remain
usable. The existing admission/disposal race keeps its exact callback-count assertions. A
Release-only warmed-rental ping probe records precise process allocations and duration medians
and sample shares without thresholds. No public API, wire message, error code or persistent
format changes.

Runtime reference consulted: [.NET 10 `dotnet/runtime` v10.0.0](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenSource.cs#L284),
`src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenSource.cs:284–329`
(queued cancellation), `:483–514` (source disposal), and `:680–689` (callback registration
ownership), and `:829–846` (linked parent-registration cleanup). No code was copied. This corrects
the exchange-join guarantee of #1313.

## Wire client boundary

This package supplies wire clients. The old application model's Database integration was removed
in #1869. The retired HTTP command client used command and observation envelopes and a bootstrap
credential. Health checks use the hosting listener’s bare routes.

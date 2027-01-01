# Assimalign.Cohesion.Database.Client — Design

`DatabaseConnectionSettings.Parse` trims the key and value of each pair, including
`Database`, before validation. An empty or whitespace-only value fails. The typed
`DatabaseConnectionSettings.For` and the `DatabaseClient` constructor validate the supplied
database name verbatim with the shared `Database.Types/shared/DatabaseNames` rule.
Settings remain mutable. Each `ConnectAsync` validates a snapshot before reusing a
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
All three layers reject model roots and
Catalog/Storage/Security/Tcp implementation families (including
retired identities), plus Database root and shared
Storage/Transactions/Indexing/Memory/Embedded/Hosting.
Shared Types/Execution/Language/Protocol/Security and model
Protocol contracts are independently named.
The implementation uses Framework MSBuild-compatible path normalization and has no opt-out.

## Contract-only dependencies

Direct references are Database.Protocol, Database.Types and Connections. Wire contracts live in each
model Protocol assembly, shared by client and engine. This client has no engine, area-root, storage,
transaction, indexing, model parser or schema reference. Cache.Client remains an empty placeholder.
Engine-free trimming and NativeAOT coverage lives in
Database.Client/samples/Assimalign.Cohesion.Database.Client.AotSample. The resource-database
workflow publishes and runs it in the NativeAOT job, rejects IL2xxx/IL3xxx warnings, and executes
its pre-trim compiler-closure guard during publish.

The NativeAOT canary also runs a real twenty-path graph exchange against an in-memory wire peer
(#1539). It exercises bounded frame batching, callback-scoped
borrowed pooled reads, the span path encoder and
the typed client's single-decode channel after trimming, retaining a path across later reads.

## Clients, connections and exceptions

Each of the five clients derives from `DatabaseClient`. Its `Create` factory takes the model's
sealed `DatabaseClientOptions` subclass. The protected client constructor validates the
settings and transport factory, binds the model's family and sizes the pool. Creation is local.
The model's typed `ConnectAsync` awaits the non-virtual base method and casts the result once.

The base obtains an authenticated session and calls `CreateConnectionCore` to make a fresh
model connection. It attaches the session exactly once before returning the connection.
A factory exception or null result returns the session and its slot. An internal
`DatabaseConnector` owns the transport, frame reader and writer, handshake agreement and health.
Only this connector goes back into the pool. The sealed model connection is itself the lease.

`DatabaseConnection` owns exchange admission and disposal. Its protected, non-virtual
`ExecuteAsync<TResult>` and `ExecuteStreamingAsync` run model or application exchanges.
After disposal, operations throw `ObjectDisposedException` and `IsOpen` returns false.
`Database`, `Principal`, `ServerVersion` and `Capabilities` keep their handshake values so
diagnostics can finish after pool return. A stale reference cannot use or close a later session.

A broken path stream or SQL copy can release its session before the caller closes the
connection. The protected `ReleaseFailedExchangeAsync` discards the session and blocks further
I/O. Until explicit closure, the model can still trace a later request and its rejection.
`DisposeAsync` and `AbortAsync` join that same return and close the connection to new requests
before their start events.

`DatabaseClientException` derives from `System.Exception`. The client supplies its sealed leaf
through `CreateExceptionCore` so a shared dial, handshake, execution or download failure reaches
the caller as the model's own exception. The base exposes the protocol `Code` and a read-only
`Diagnostics` snapshot, ordered stably by source offset, unlocated entries last. An empty list
means no diagnostics. The underlying cause, if any, is the direct `InnerException`. Connection
text errors use an internal leaf because parsing needs no client. A single
`catch (DatabaseClientException)` handles all these failures.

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
    GraphClient["Database.Graph.Client"] --> Client
    GraphClient --> Graph["Database.Graph.Protocol"]
    DocumentClient["Database.Documents.Client"] --> Client
    DocumentClient --> Documents["Database.Documents.Protocol"]
    Client --> Protocol["Database.Protocol"]
    Graph --> Protocol
    Documents --> Protocol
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
| Database.Graph.Client | Graph statements, scalar results and path enumeration |
| Database.Documents.Client | OQL and document commands, JSON parameters and results |
| Model protocol packages | Model identifiers and payload codecs |

The pool captures the exact immutable `ProtocolMessageFamily` instance
supplied by the model. Every connection uses a `ProtocolChannel`
bound to that family throughout its lifetime. A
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

Creation performs no I/O. `ConnectAsync` opens or reuses an authenticated session.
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
protected `MarkResponseComplete` before it throws. A failed exchange without
completion evidence discards the session. Successful return already guarantees a complete
response, so a successful exchange never marks anything. Framing violations,
transport failure, and an unfinished response invalidate the connection.
An exchange cancellation also aborts its already unusable transport immediately, before lease
disposal, so a server blocked delivering a response can unwind and release its resources.
The transport uses its standard abort reason, keeping the caller cancellation local rather than
propagating its token through an in-memory peer pipe. The original cancellation remains the
outcome if a custom transport abort throws; that cleanup
failure is retained in exception data. Every model using DatabaseConnector shares this rule.
The broken lease rejects reuse, and pool return discards its connector and releases the slot.

SQL, Key-Value and Graph certify a complete response for `ParseFailure` and `ExecutionFailure`
before result frames. SQL also certifies `ExecutionFailure` after partial result frames (#1651).
The SQL exchange discards its partial rows. A late `ParseFailure` leaves the response uncertified.
Documents certifies a completely decoded statement `Failure`, even after partial rows.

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
a connect timeout. It throws the model exception with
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
`ConnectAsync` then releases the pool slot, so an unreachable endpoint never exhausts the
pool. SQL and Key-Value map this code to their `ConnectionFailure` kind. All models expose the
original protocol code.

A transport break during the handshake without a rejection gives `Internal`, with the transport
exception inside when there is one. A clean EOF while awaiting a frame gives "The server closed
the connection during the startup handshake before sending the expected response." A reset gives
the transport's error. The TCP transport completes the connection's input with the raw
`SocketException` of a reset, and a `SocketException` is not an `IOException`, so the
handshake and the exchanges translate `IOException`, `SocketException`,
`ConnectionAbortedException` and `ConnectionResetException` alike. No transport
exception leaves `ConnectAsync` or `ExecuteAsync` raw.

The diagram shows how a client opens a new session and reports each failure.

```mermaid
flowchart TD
    Connect["ConnectAsync"] --> Dial["IDuplexConnectionFactory.ConnectAsync"]
    Dial -->|connected| Handshake["startup, authenticate, ready"]
    Dial -->|"caller canceled"| Canceled["OperationCanceledException"]
    Dial -->|ObjectDisposedException| Disposed["ObjectDisposedException"]
    Dial -->|"transport failure or timeout"| Failed["ConnectionFailure with cause"]
    Handshake -->|"transport closed or reset"| Broken["Internal"]
    Handshake -->|"invalid error frame"| Violation["ProtocolViolation"]
    Handshake -->|error frame| Rejected["Server code"]
    Handshake -->|ready| Connected["Model connection"]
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
join or release of the pool slot. Only a return that overlaps an operation allocates a task
to join it. No pool lock is acquired under the lease lock.

Only one exchange may use a connection at a time. An overlapping exchange is rejected
before it writes any frames. Disposing a connection cancels and joins its current
operation before returning the rental, so an active exchange cannot enter the idle
pool. Disposal and failure release each rental exactly once.

`DatabaseConnection.AbortAsync` explicitly discards a rental when a model cannot
reset its application-level session state. It marks the connection unusable before
cancelling/joining any active exchange and disposing the rental, so the pool closes
its transport instead of reusing the session. This is non-cancellable; abort on an already-returned
lease joins the same return task as repeated disposal, without touching the connector. It makes no
claim about whether the server completed an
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
The connection base owns the asynchronous producer, bounded handoff, cancellation
and read stream. The model owns framing semantics, metadata,
counts, and acknowledgements; it never owns the handoff queue or producer task.
Startup failures reach the opening call. After startup, failures reach stream reads.
Streaming frame adapters normalize completed transport pipes that report
`InvalidOperationException` into transport failures. This normalization is confined
to streaming frame I/O; materialized SQL and Key-Value exchanges retain their
existing transport exception behavior, and caller stream exceptions are unchanged.

The caller owns the connection. After `DatabaseConnection.ExecuteStreamingAsync` starts the
producer, the operation stays active until terminal verification or failure. A verified
transfer leaves the connection open for another operation. Failed or abandoned transfers
discard the session. Disposing the stream after verified completion leaves the caller
responsible for disposing the connection.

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

The stream and connection have distinct lifetimes.

```mermaid
stateDiagram-v2
    [*] --> Opening: admit exchange
    Opening --> Streaming: validate startup
    Opening --> Broken: failure or cancellation
    Streaming --> Completed: verify terminal response
    Streaming --> Broken: failure, cancellation, or early disposal
    Completed --> Available: release operation slot
    Available --> Returned: dispose healthy connection
    Broken --> Closed: join producer and close session
    Returned --> [*]
    Closed --> [*]
```

Blob uses this exchange for byte downloads. Graph streams decoded paths through its own
typed channel in a `DatabaseProtocolExchange<bool>`.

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
| 5 | `ConnectionRented` | Verbose | `Pool` | `database`, `reused`, `waitedMilliseconds` (the wait for a pool slot; a new connection's dial is event 1's duration) | `ConnectAsync` |
| 6 | `ConnectionReturned` | Verbose | `Pool` | `database`, `pooled` (false when the connection closes instead) | `ReturnAsync` |
| 7 | `ExchangeFailed` | Verbose | — | `database`, `code`, `exceptionType` (never the message, see below) | `ExecuteAsync`, for every coded failure of an exchange, including one that leaves the response incomplete. When the response was incomplete the connection does not survive, and this Verbose event is the only record of the loss; it is not reported as `ConnectionBroken`. The model client's own failure event is the operator-facing record |
| 8 | `DownloadReleaseFailed` | Warning | — | `database`, `exceptionType`, `exceptionMessage` | the download stream, when returning a failed download's rental fails (swallowed: the download's own failure stays the caller's) |

A failure during the open is `ConnectionOpenFailed` only: a connection that never opened is not
broken. It is captured by an exception filter that declines it, so it reaches the caller unchanged,
and written from the open's `finally` once the throwing call unwound. Endpoints and database names
are written; connection strings, credentials and statement text never are.

**The failure rule** (the area's, `docs/resources/Database/DESIGN.md`, "Diagnostics"). A
statement-level server error can quote user data the core cannot recognize: the key-value server
names a conflicting key in hexadecimal, the Blob server names a missing or existing blob, and a
parse error can quote a fragment of the statement. `ExchangeFailed` therefore writes the failure's
code and exception type only, as every model client's failure event does. The lifecycle events
retain the endpoint or handshake refusal for a failed open, the transport or protocol fault for a
broken connection, and the exception message for a failed release.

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
once, from the stream's swallowing catch, and event 7 with its code
and type and no server message), and the four
counters.

## Settings and compatibility

Connection strings carry database, principal, password, endpoint, and pool size. Drivers are
typed `IDuplexConnectionFactory` options, composed statically. Typed endpoints also
support in-memory transports. The endpoint selects the model; startup carries no
model discriminator.

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication. SQL callers use `SqlClient` and
`SqlConnection`. The client binds the pool and its internal exchanges to `SqlProtocol.Family`.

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


## Implementing an exchange

Models and applications derive from the public exchange bases. The connection runs the exchange
through internal entry points, keeping its reader and writer inside the operation. Generic
parameters belong to the exchange type or to the connection's non-virtual execution method.
This avoids generic virtual dispatch under NativeAOT.

- Derive from `DatabaseProtocolExchange<TResult>` and implement `ExecuteCoreAsync` for a complete
  response. The internal entry clears completion evidence before every run. Calling
  `MarkResponseComplete` after decoding a terminal refusal lets the pool reuse a healthy session.
- Derive from `DatabaseStreamingExchange` and implement `OpenCoreAsync` and `CopyToCoreAsync`
  for a bounded byte stream.

See the [application example](OVERVIEW.md#application-exchanges).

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

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning
threads. Ordinary async driver continuations stay on their actor scheduler, without changing
SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings
impose no parallel-thread cap. See the
[scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every
original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and
:71–103 use LongRunning stress drivers. No code was copied.

## Server-reported transaction reset (#1540)

The exact two-byte statement Ready carries transaction I/T/E plus retained state 0/1.
SQL reports currval/lastval entries and settings different from their initial reset values;
Graph/Documents report zero. ProtocolMessageFamily declares the reset statement (SQL: DISCARD ALL),
which the client uses to clear retained state. Pool return rolls back an open transaction,
reads its Ready, and resets only when that Ready still reports retained state. An already clean
Idle return sends nothing and allocates no reset timer. A user DISCARD avoids another reset.
Reuse requires Idle and zero retained state after cleanup. Reset failure or timeout closes the
connector. Scripted peers and live InMemory/TCP stream
counters cover idle, SELECT, open transaction,
nextval and user-discarded leases, including waiters in a one-slot pool. No model reference,
public bridge, new message identifier or capability is introduced.

The shared client drains statement status before returning to the caller. Cleanup runs
outside the pool lock. The rollback reply and its Ready drain each have a five-second
bound. A missing or invalid status discards the connector.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards
retain their argument names and exception types.

## Debugger inspection

Model clients and connections inherit the base debugger views. They omit live state that
requires a lock. Inspecting a download never invokes transport callbacks or reads data.
See the
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).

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
and sample shares without thresholds.

The cancellation callback contract follows .NET 10
`src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenSource.cs`,
lines 284–329 (queued cancellation), 483–514 (source disposal), 680–689 (callback registration
ownership) and 829–846 (linked parent-registration cleanup).

## Wire client boundary

This package supplies wire clients. Health checks use the hosting listener’s bare routes.

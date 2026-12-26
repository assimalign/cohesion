# Assimalign.Cohesion.Database.KeyValuePair.Client — Design

## Savepoint adapter conformance (#1726, XT-5)

SavepointAdapterWireTests runs real KeyValuePair mutations on InMemory and TCP under the server
session's host-owned transaction and kernel savepoint, following the existing transaction-failure
corpus. Both protocols keep their existing lack of transaction-control messages. The shared
failure schedule exercises index erase/clear, memory restoration before/after mutation and
three physical undo brackets; target retry or whole rollback must permit an exact subsequent
commit. Test-only accessors reach the existing coordinator/context; shipped boundaries do not change.

Wire adapter recovery covers target, outer and root over InMemory and TCP, including index
and memory failures reached only after newer real undo brackets have committed.

## Terminal TCP conformance (#1087)

The real KeyValueClient and model server run missing-database handshakes on InMemory and
loopback TCP for at least one second and 200 consecutive coded refusals per transport. The
tests assert DatabaseNotFound and ConnectionFailure kind and reuse a one-slot pool to expose leaked failed rentals.
TCP also covers 200 authentication and capacity refusals through the typed client, 200
unsupported-major handshakes through the public protocol (production clients send Current),
and 200 idle and graceful-stop notices surfaced by the next concrete-client operation.

## Contract-only dependencies

Direct references are Database.Client, KeyValuePair.Protocol, Database.Types, Database.Protocol and Connections. Wire contracts live in each model Protocol assembly, shared by client and engine. This client has no engine, area-root, storage, transaction, indexing, model parser or schema reference. Cache.Client remains an empty placeholder. Engine-free trimming and NativeAOT coverage lives in Database.Client/samples/Assimalign.Cohesion.Database.Client.AotSample.

## Client exception ownership

`KeyValueClientException` derives directly from `System.Exception`. It preserves constructors, wire codes,
inner exception and connection-usability behavior. Its locally declared `Diagnostics` has the
read-only collection that the server sent, such as `CV06105` for an entry that is too large, and it is
empty when there is none. Engine-side `DatabaseException` remains in the area root; catching it no longer
catches remote client failures.

The key-value client owns command construction, parameter encoding, result
materialization, typed outcomes, error mapping, and telemetry. The shared client
owns pooling, handshake, framing, and exchange lifetime.

## Family position

The client references shared mechanism and the key-value wire family:

```mermaid
flowchart LR
    KvClient["Database.KeyValuePair.Client"] --> Client["Database.Client"]
    KvClient --> Kv["Database.KeyValuePair.Protocol"]
    Client --> Protocol["Database.Protocol"]
    Kv --> Protocol
```

| Package | Role |
| --- | --- |
| Database.KeyValuePair.Client | Command/result policy and materialization |
| Database.Client | Pooling, handshake, framed exchange lifetime |
| Database.KeyValuePair.Protocol | Family identifiers and payload codecs |
| Database.Protocol | Shared framing and immutable family binding |

## Wire ownership

`KeyValueClient.Create` binds its pool to `KeyValueProtocol.Family`.
`KeyValueExecuteExchange`, a `DatabaseProtocolExchange<KeyValueProtocolResult>`,
encodes parameters, writes the command, and materializes the complete response
before returning its private result to the typed connection.
The model's [command specification](../../Assimalign.Cohesion.Database.KeyValuePair/docs/COMMANDS.md)
defines command grammar and operation result shapes. Payload layouts are unchanged; see
[coded command failures](#coded-command-failures-1105) for negotiation and error text.

`Database.KeyValuePair.Protocol` supplies the codecs independently of the engine.
The client references that contract assembly and shared client infrastructure;
its dependency closure contains no engine, catalog or storage implementation.

Keys and values remain byte-oriented and use `DatabaseValueCodec` binary
components. Typed serialization belongs to consumers; public client entry/range
types remain independent from engine request types.

`InvokeFunctionAsync` copies values assignable to `byte[]` as binary. The
client refuses other CLR arrays with `CV02017` before sending the command.
Unsupported collections such as `List<int>` raise `ArgumentException`.
A vector receives `CV02017` from the server. The connection stays usable.

## Catalog reads

`GetKeySpacesAsync` sends `KEYSPACES` through the existing Execute exchange without a
capability check. It validates the names and types of the six columns, each row's shape,
and the query affected count after consuming ResultComplete. A mismatched result reports
`MalformedResult` and the connection stays usable.

`GetFunctionsAsync` sends the empty `ListFunctions` request and materializes one
`KeyValueClientFunction` per registered overload. The result carries the function name,
ordered `DatabaseType` parameters, return type and whether the registration calls the
body on NULL input. No registrations yield an empty list. Both catalog methods return the
same materialized collection shape as `ScanAsync`. See [COMMANDS.md](../../Assimalign.Cohesion.Database.KeyValuePair/docs/COMMANDS.md#function-discovery).

The client sends an empty ListFunctions request (68) for the connected database.

## Database statistics

`GetStatisticsAsync` returns one `KeyValueClientStatistics` value. It sends an empty `Statistics` request for the connected database. After ResultComplete
the client checks affected count `-1`, the two ordered Int64 columns, one row
and two nonnegative Int64 values. Invalid shapes raise `MalformedResult`. These
refusals leave the connection usable.

The [engine counter](../../Assimalign.Cohesion.Database.KeyValuePair/docs/DESIGN.md#database-statistics)
returns a fresh committed count plus any changes pending in this session.
`ApproximateBytes` sums raw live key and value lengths. It excludes encoding,
version history, indexes and storage overhead. The engine updates a fixed record
with entry writes, and the client never requests a scan.

## Conditional outcomes

An etag mismatch is a first-class outcome: conditional put returns
`KeyValueWriteResult` with `Applied` and the new-or-current etag; conditional
delete returns a boolean. Staleness calls for rereading. A command that waited for
another writer of its key works on what that one left, so it reports no conflict; only a command
in a snapshot transaction that the host opened for the session does, as `ExecutionFailure`.
Unconditional put returns its new etag directly.

`WriteAsync` sends any number of puts and deletes as one
[`WRITE`](../../Assimalign.Cohesion.Database.KeyValuePair/docs/COMMANDS.md#semantics-and-result-shapes)
command. All of them apply, or none of them does.

- **The list goes out as it is.** The client refuses only an empty list. That a key has one write at
  most is the server's rule, and its refusal (`CV00004`) keeps the connection usable.
- **It returns one `KeyValueWriteResult` for each write**, and `Applied` is the same in all of them. A
  type for the whole outcome would have to carry the same list of etags. On a miss these are the
  current ones, so the caller knows which entries it has to read again.
- **One command is one frame**, so a request holds at most 16 MiB with its keys, values and command
  text. A larger one is never sent, and it breaks the connection as a too large `PutAsync` does.

## Errors, lifecycle, and telemetry

The typed connection captures its immutable database name when it receives the shared lease
(#1313). Operation diagnostics can finish after disposal returns that lease, whose members then
refuse access. The cached name keeps diagnostics independent of the returned rental.

`KeyValueClientException : Exception` maps wire codes to model error
kinds and preserves the code. `MalformedResult` identifies a completed response
that does not match the typed operation's values; no unread frames remain.
Framing/decoder failure or cancellation during an exchange invalidates the shared
connection. A result row whose bytes cannot be decoded is such a failure and is reported as
`ProtocolViolation`. Disposing a healthy typed connection returns its session to the pool;
disposing the client disposes that pool.

A failed dial reaches `ConnectAsync` as the core's `DatabaseClientException` with
`ProtocolErrorCode.ConnectionFailure` (owner decision 39; the core's `DESIGN.md`,
"Lifecycle and errors"). It maps to `KeyValueClientErrorKind.ConnectionFailure`, like a
handshake rejection, and the core exception, which keeps the transport's exception, is
the inner exception. A canceled dial throws `OperationCanceledException` unchanged
(`KeyValueClientDialFailureTests`).

Observers report grammar text, counts, and elapsed time. Key/value bytes are never
included. Observer exceptions cannot fault an operation or mask its exception. An
observer derives from the abstract `KeyValueClientObserver`, whose three hooks are
`protected internal virtual` with empty bodies: it overrides only what it records, and
only the owning `KeyValueConnection` fires them.

## Diagnostics

The client reports through one internal event source named for its assembly,
`Assimalign.Cohesion.Database.KeyValuePair.Client`
(`src/Internal/EventSource/KeyValueClientEventSource.cs`), written by `KeyValueConnection`'s one
command path. Its ids, names and payloads are the SQL client's, so one query reads both. Start and
stop carry the `Commands` keyword (`0x1`).

| Id | Event | Level | Keyword | Payload |
| --- | --- | --- | --- | --- |
| 1 | `CommandStart` | Verbose | `Commands` | `database`, `parameterCount` |
| 2 | `CommandStop` | Verbose | `Commands` | `database`, `status` (`Success`, `Error` or `Cancelled`), `rowCount`, `affectedCount` (both -1 unless `Success`), `durationMilliseconds` |
| 3 | `CommandFailed` | Error | — | `database`, `errorKind` (`KeyValueClientErrorKind`; empty for an uncoded failure), `code` (the wire code; empty for an uncoded failure), `exceptionType`, `durationMilliseconds` |
| 4 | `ObserverFailed` | Warning | — | `database`, `callback` (`OnExecuting`, `OnExecuted` or `OnFailed`), `exceptionType`, `exceptionMessage` |

Keys, values and the command text are never written, as the observers never receive key or value
bytes. Nor is the server's message: it names a conflicting key in hexadecimal (`Write-write
conflict on key '…'`), so event 3 writes the error kind, the wire code and the exception's type
only (the area's failure rule, `docs/resources/Database/DESIGN.md`, "Diagnostics"); no redaction
is needed, and none is done. **Every start has a stop**: the command writes its end from a
`finally`, before its observer hears of it: event 3 and then `CommandStop` with `Error` for a coded
or an uncoded failure (an overlapping exchange, a disposed connection), `CommandStop` with
`Cancelled` and no failure for a cancellation, which is how a timeout surfaces. A command fails
with an Error whatever its cause; a `MalformedResult` the typed operation raises after a completed
response is not a command failure. As `System.Net.Http`'s `RequestStop`, `CommandStop` is written
only for a command whose `CommandStart` was written; event 3 is written either way. Event 4 makes
visible an observer failure the client swallows.
No counters. The command path already takes the timestamp its observer receives, so the events add
only `IsEnabled` checks while nobody listens.

`KeyValueClientEventSourceTests` checks the name, the strict manifest, a put and a refused scan
under an observer whose every hook throws (each event once, in order, with its payload, the
failure's stop after it, and no key, value or command text), a cancelled command (a `Cancelled`
stop), a write-write conflict whose server message names the key, which neither event 3 nor
the core's events write, and, by direct writes, an uncoded failure (empty kind and code) and a stop
written only after a written start. The test assembly's observers override the hooks as
`protected internal`, which the project's test-only `InternalsVisibleTo` requires (CS0507).

## Materialized scans, AOT, and non-goals

Materialized scans are this package's policy. Use a range limit to bound results;
cursor composition can resume after the last key. An incremental API can be added
here without changing shared result policy.

Null or zero-length scan bounds mean absent, including a null `byte[]` implicitly
converted to nullable memory (#1088). The client validates conflicts only among
non-empty bounds and omits empty clauses and their parameters from the command.

Encoding and materialization use no reflection or runtime code generation.
Wire transactions, typed serialization, caching, retry policy, and rent-time
liveness pings remain outside this surface. `WriteAsync` covers the writes that belong
together without holding locks between two requests.

## Phase 29 composition migration

The TCP end-to-end fixture now registers `AddKeyValueEngine` with a nested deferred
`AddServer` factory. Build constructs the engine and listener/server, then the
fixture retrieves the engine from the built context for provisioning. The
application owns the engine and the engine owns its server/listener; disposing
the application closes this whole graph before the restart-recovery composition.
Wire/client behavior and protocol remain unchanged.

## Concrete types (concrete-types plan, phase 5, #1261)

The package exposes the following concrete types.

| Type | Shape | Was |
|---|---|---|
| `KeyValueClient` | sealed; `Create(KeyValueClientOptions)` over a private constructor | the static `KeyValueClient` factory, `IKeyValueClient` and the internal `DefaultKeyValueClient` |
| `KeyValueConnection` | sealed; internal constructor; moved out of `Internal/` | `IKeyValueConnection` and the internal `KeyValueConnection` |
| `KeyValueClientObserver` | abstract; protected constructor; `protected internal virtual` hooks with empty bodies | `IKeyValueClientObserver` |

- **Why the observer is abstract.** It is an inverted seam (`database-area.md`, rule 2): the
  application supplies it through `KeyValueClientOptions.Observer` and the connection fires it; no
  observer ships. Its constructor is protected (rule 3), and it carries the deviation marker.
  `KeyValueClientTests.PutAsync_WithPartialThrowingObserver_ShouldNotFaultCommands` covers a
  one-hook observer that throws.
- **Result collections.** `ScanAsync` returns an array, empty when nothing matches, never null
  (rule 9). `GetAsync` returns null for a key with no visible entry: null means absent there, which
  the rule leaves alone.
- **What changed for a caller.** `IKeyValueClient` and `IKeyValueConnection` become
  `KeyValueClient` and `KeyValueConnection`, and an
  observer overrides `protected` hooks instead of implementing public ones. An observer cannot
  forward to another observer instance: outside this assembly the hooks are protected (CS1540),
  so an application that needs several sinks fans out inside one subclass (owner decision 38, 2026-10-07).
- **Disposal is final for the instance.** The pool now reuses an internal connector behind a new core lease on
  every rent (#1313); `KeyValueConnection` keeps its own disposed flag, as `GraphConnection` and
  `BlobConnection` do: after `DisposeAsync` every command throws `ObjectDisposedException` before
  the observer runs, and a second dispose does nothing. Before the P5 review a stale
  `KeyValueConnection` ran its commands on whichever caller had rented the session next, and a
  second dispose returned that caller's rental
  (`KeyValueClientTests.GetAsync_AfterDisposeAndReRent_ShouldThrowObjectDisposedException`).

## Duplex transport composition

`ConnectionFactory` accepts `IDuplexConnectionFactory`. The shared client reads and writes
framed bytes through the returned `IDuplexConnection`; the common `IConnection` root carries
identity, features and lifecycle only. TCP, InMemory and TLS-layered duplex factories satisfy
this contract. The pool owns each established connection and disposes it when discarded or
when the pool closes; transport disposal has signaled `ConnectionClosed` before it completes.

## Coded command failures (#1105)

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication.
A coded command error arrives as Diagnostics followed by Error. The client exposes
the model code through KeyValueClientException.Diagnostics and the protocol category
through KeyValueClientException.Code. ListFunctions (68) and Statistics (69) are
available on every connection.
Empty command text receives ParseFailure and diagnostic CV00001. A statement failure leaves the session ready.

## KeyValuePair diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Debugger inspection (#1470)

Client debugger views expose the captured database name, stored materialized-result metadata and owned-row field counts. They omit live connection state, transport settings and row-value buffers, and perform no result enumeration or decoding.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Registered scalar CALL

`ValueTask<object?> KeyValueConnection.InvokeFunctionAsync(KeyValueFunctionName name,
IReadOnlyList<object?> arguments, CancellationToken cancellationToken = default)` constructs
`CALL name @p0 @p1` with invariant ordinal parameter names and existing Execute frames.
Names use the shared Protocol value object; default names and unsupported CLR values are
refused locally. Arguments are exact native primitives (NULL through Guid, codec tags 0–16),
with no widening. Binary arguments are copied and binary results are caller-owned byte arrays.
The response must have one primitive `value` column, exactly one row and affected count -1.

The server owns registrations, overload selection, NULL handling and execution. Resolution
CV01018–21, callback CV05003 and declared-result CV02016 retain ExecutionFailure and the code
once in text; ordinary refusals keep the connection usable. The callback is trusted application
code, not sandboxed. Cancellation and malformed/framing failures retain existing pool policy.
The client imports only KV.Protocol for the name and wire contracts: no engine, function catalog,
storage, transaction or dynamic/reflection dependency is added. No new message or wire version.

An already-canceled CALL token is observed after disposed/name/list guards and before command
construction, binary copying, telemetry or exchange admission. Its OperationCanceledException
retains the caller's token and leaves the rental healthy. Once an exchange is admitted,
existing linked-token, cancellation and pool policy applies.

Application callback timeouts and I/O failures are CV05003/ExecutionFailure and retain the
exact reusable server session. They are not transport or engine-storage failures.

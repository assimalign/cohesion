# Blob client design

## Borrowed wire transaction scopes (#1726, XT-5)

The Blob protocol has no transaction-control messages and its pump serializes exchanges, so
pipelined frames cannot execute a COMMIT or ROLLBACK during a transfer. The host can nevertheless
end the server session's transaction between container lookup and stream admission; connection
lifetime cancellation and session disposal can also end it. Upload admission checks the captured
transaction identity under the existing operation reservation and refuses a stale host with
CK04005 instead of starting autocommit. Every failed upload aborts the destination's own operation
before buffered stream disposal, including protocol validation failures with a live lifetime token.
Pre-operation protocol failures also abort the host before
terminal I/O, retaining their exact cause.

Downloads select metadata and content from one catalog record and pinned operation snapshot,
including READ COMMITTED during a concurrent replacement. EOF releases the operation before
TransferComplete is written, so immediate host COMMIT cannot encounter the read hold. Protocol
acknowledgement failures abort the borrowed read operation before disposal and retain their cause.
Only an automatically created envelope is committed/disposed by the server. No monitor spans a
transport await; the XT-4 admission and end ordering, public API and storage format 5 are unchanged.
Deterministic tests cover both transports, stale host COMMIT/ROLLBACK, wrong-length completion
while the lifetime is live, pre-operation failure, failed
downloads, immediate commit, and replacement
of a 20,000-byte version by a 30,000-byte version while the original download remains pinned.

Wire adapter recovery covers target, outer and root over InMemory and TCP, including index
and memory failures reached only after newer real undo brackets have committed.

## Savepoint adapter conformance (#1726, XT-5)

SavepointAdapterWireTests runs real Blob mutations on InMemory and TCP under the server
session's host-owned transaction and kernel savepoint, following the existing transaction-failure
corpus. The Blob protocol retains its existing lack of transaction-control messages. The shared
failure schedule exercises index erase/clear, memory restoration before/after mutation and
three physical undo brackets; target/outer retry or whole rollback must permit an exact subsequent
commit. Test-only accessors reach the existing
coordinator/context; shipped boundaries do not change.

## Terminal TCP conformance (#1087)

The real BlobClient and model server run missing-database handshakes on InMemory and
loopback TCP for at least one second and 200 consecutive coded refusals per transport. The
tests assert DatabaseNotFound and reuse a one-slot pool to expose leaked failed rentals.

## Contract-only dependencies

Direct references are Database.Client, Blob.Protocol, Database.Types, Database.Protocol and
Connections. Wire contracts live in each model Protocol assembly, shared by client and engine. This
client has no engine, area-root, storage, transaction, indexing, model parser or schema reference.
Cache.Client remains an empty placeholder. Engine-free trimming and NativeAOT coverage lives in
Database.Client/samples/Assimalign.Cohesion.Database.Client.AotSample.

## Client exception ownership

`BlobClient` derives from `DatabaseClient`. Its `Create` factory takes `BlobClientOptions`,
which inherits `Settings` and `ConnectionFactory` from `DatabaseClientOptions`.
`BlobClient.ConnectAsync` awaits the base method and casts once to `BlobConnection`.
`BlobConnection` runs uploads and listings through `DatabaseConnection.ExecuteAsync`
and uses `DatabaseConnection.ExecuteStreamingAsync` for downloads.

`BlobClientException` derives from `DatabaseClientException`. The shared client calls
`BlobClient.CreateExceptionCore` for its own failures. The inherited `Code` gives the
protocol category and `Diagnostics` holds a read-only snapshot, empty when the server supplies
none. A transport failure is the direct `InnerException`.

## Ownership and family

The typed client binds its pool to the exact `BlobProtocol.Family` instance.
The handshake fixes `Database`, `Principal`, `ServerVersion` and `Capabilities`.
They remain readable on `BlobConnection` after disposal.
Blob requests carry container and object names only. The client never chooses a concrete
transport and owns no parallel handshake, frame parser, or connection pool.

The dependency arrows below point from each consuming package to its dependency.

```mermaid
flowchart LR
    Client["Database.Blob.Client"] --> Shared["Database.Client"]
    Client --> Blob["Database.Blob.Protocol"]
    Client --> Connections["Connections abstractions"]
    Client --> Protocol["Database.Protocol"]
    Shared --> Protocol
    Blob --> Protocol
```

| Package | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.Database.Blob.Client` | Typed operation APIs, Blob transfer validation, bounded list materialization, client errors |
| `Assimalign.Cohesion.Database.Client` | Pool leases, transport dialing, startup handshake, framed exchanges, bounded streaming lifetime |
| `Assimalign.Cohesion.Database.Blob.Protocol` | Blob wire messages, codecs, family identity, transferred values, and shared transfer state machine |
| `Assimalign.Cohesion.Database.Blob` | Blob engine, catalog, storage, publication, and server lifecycle |
| `Assimalign.Cohesion.Database.Protocol` | Family validation, frame envelope, startup and error vocabulary |
| `Assimalign.Cohesion.Connections` | Transport-neutral connection factory |

`Blob.Protocol` owns only the wire contracts and transfer mechanics. The Blob engine and server
remain in `Assimalign.Cohesion.Database.Blob`, which this client does not reference.

Blob uses the shared streaming exchange contract. Explicit codecs and ordinary generic
delegates keep the implementation compatible with `net11.0` and NativeAOT without reflection.

## Upload and atomic publication

Upload sends `Write(container, name, overwrite)` followed by `BlobProtocolTransfer.SendAsync`.
The shared Blob helper sends start metadata, reads one at-most-65,536-byte source chunk,
sends it, and waits for a cumulative acknowledgement before advancing the source. It verifies
known length and finishes with `TransferComplete(actualLength)`. The client then requires a
second `TransferComplete` from the server with the same count.
The caller's stream stays open on success, cancellation, and failure.

Acknowledgement of each chunk only establishes destination acceptance. After verifying transfer
completion and disposing the destination, the server commits its own transaction or leaves the
write in the host's open transaction. In either case commit publishes the metadata. Premature
EOF, incorrect counts, failed source reads, cancellation, or disconnect during reception abort
the transaction. A preexisting blob remains visible until replacement commits; no partial
replacement or partial new blob is readable.

There is no idempotency token or exactly-once claim. If the client sends completion and then
loses the connection or is canceled, the server may already have committed the complete blob.
A failed client call alone cannot distinguish that outcome from an aborted upload. Successful
return is stronger: it confirms receipt of the matching upload acknowledgement.

## Streaming downloads and bounded memory

The connection's immutable database name remains available for diagnostics after stream
cleanup has returned the session.

Downloads derive from `DatabaseStreamingExchange`. Its `OpenCoreAsync` phase sends the Blob read
request and validates `TransferStart`; `DownloadAsync` returns only after that validation,
so errors before startup fail the method itself. Its `CopyToCoreAsync` phase passes the metadata,
frame adapters, and borrowed destination stream to `BlobProtocolTransfer.ReceiveAsync`, which
verifies chunks, counts, acknowledgements, and terminal completion. This is Blob-specific wire
work. The shared client runs the producer and owns the content stream and its lifetime.
`DownloadAsync` returns that stream directly.

The shared content stream reads from a single-slot bounded queue. The shared destination
adapter copies received content into entries no larger than 65,536 bytes because incoming
frame payload ownership belongs to the frame reader. Once the queue fills, destination writes
wait for consumer progress, which also stops further protocol acknowledgements. Content memory
is bounded by the consumer's
current chunk, one queued chunk, a pending destination chunk, and a fixed number of frame/source
buffers, independent of object length. Caller-controlled read/copy buffers are additional.
The server must use file-backed storage for objects larger than its heap; an in-memory engine
necessarily retains its stored content.

The sequence shows when streaming may return to the caller while the shared exchange stays active.

```mermaid
sequenceDiagram
    participant A as Application
    participant C as Blob client
    participant E as Shared exchange
    participant S as Blob server
    A->>C: DownloadAsync
    C->>E: ExecuteStreamingAsync
    E->>S: Read
    S-->>E: TransferStart
    E-->>C: Shared stream after startup validation
    C-->>A: Stream
    loop Bounded content flow
        S-->>E: Chunk
        E->>E: Await bounded destination write
        A->>E: ReadAsync
        E-->>S: ChunkAcknowledgement
    end
    S-->>E: TransferComplete
    E-->>A: EOF after verified completion and queued content
```

The shared producer records failure independently of queue completion. Reads consult that sticky
failure before returning content and before returning EOF. Queue exhaustion alone never
means success: EOF requires verified protocol completion. A server error, connection truncation,
or invalid count throws `BlobClientException`, even if earlier reads yielded valid chunks.
Subsequent reads continue to throw. Consumers must discard partial destination content if a
copy fails. Streams are read-only, sequential, and reject simultaneous reads; length and seek
are unsupported even when the server declared a length.

## Cancellation, disposal, and pooled leases

Each connection allows only one exchange. Starting another while one is active fails promptly
with `InvalidOperationException`. Downloads call `DatabaseConnection.ExecuteStreamingAsync`,
so a healthy typed connection retains its caller-owned shared pool lease until connection
disposal; a background producer cannot accidentally return that lease while using frames.
Normal verified completion releases the operation slot, even if some verified bytes remain
in the download's bounded local queue. Dispose downloads before starting subsequent work.

The download-start token remains active on the returned stream. Disposing the connection
cancels and joins the active download exchange. `AbortAsync` also cancels and joins that
exchange, then discards the session even if completion wins the race. Repeated
disposal or abort awaits the same task. A read token cancels the whole transfer, including
a producer blocked on a full queue or awaiting a wire frame. Synchronous or asynchronous stream
disposal cancels an unfinished producer, waits for its completion and connection teardown, and
discards remaining queued bytes. Reads surface any recorded transfer failures.
Disposing a fully completed stream leaves the connection healthy. Connection disposal cancels
and joins any current operation before returning its lease. Disposing a pooled client follows
the shared ownership rule: dispose rented connections first.

Cancellation surfaces as `OperationCanceledException`. Failed source streams may also propagate
their own exception types; transport-style failures are translated by the shared client.
After any failed exchange, the client immediately returns its invalidated rental so transport
closure wakes the server and causes unfinished uploads to roll back. No retry or resume occurs.

## Errors and metadata operations

A model reader adapter recognizes shared `Error` frames before `BlobProtocolTransfer`
processes them. It throws `BlobClientException` with the wire code, plain message and
structured diagnostics. The pool checks the exchange's completion evidence. Blob failures
never certify that the session is reusable. Every Blob server error terminates its session,
and an abandoned transfer can leave unread frames.

Frame adapters normalize `InvalidOperationException` from completed transport pipes.
Ordinary operations use Blob adapters and downloads use the shared streaming adapters.

These adapters do not control connection health or intercept errors from caller-owned streams.
`Blob.Protocol` owns wire codecs, transfer validation, acknowledgements and metadata shapes.
`Blob.Client` owns upload-acknowledgement checks and typed exception mapping. Producer
coordination, content buffering, cancellation, and connection release belong to the shared client.

Delete accepts only an operation completion count of zero or one. Properties accepts a single
matching item followed by completion(1), or completion(0) for absence. `GetBlobsAsync`
validates prefix membership. `GetContainersAsync` sends an empty `ListContainers` request
and yields `BlobContainerProperties` in ordinal name order. The server supplies `Name`, `Owner`
(`Adhoc` or `Schema`) and `OwningSchema` (null for `Adhoc`) from the handshake database's session
snapshot. Both listings yield through a one-slot queue and verify the final item count.
Early enumeration disposal cancels the producer and invalidates an unfinished exchange. The
metadata protocol has no per-item acknowledgement; this client bounds its own queue, but a
transport without backpressure may buffer an entire listing. Blob content retains its explicit
one-chunk acknowledgement window regardless of transport behavior.

`GetContainerStatisticsAsync(container, cancellationToken)` sends `GetContainerStatistics` and
validates one `ContainerStatistics` response followed by completion with count one. It returns the
count and total content bytes of the blobs visible to the server session, along with their latest
modification time. An empty container has zero count, zero bytes and a null timestamp. This
separate exchange reads container and blob catalog metadata under one snapshot. Work grows with
the names and retained versions the server must examine, and the response has a fixed upper size.
The caller's cancellation token covers the entire exchange.

Every server error closes the connection. An operation on a missing container returns
`ExecutionFailure` and closes its connection. Rent another connection to continue. Missing blob
properties and deletion misses are normal null/false results; downloading a
missing blob is an error. Local malformed frames,
ordering mistakes, and truncation map to `ProtocolViolation`; transport failures map to `Internal`.
Deadline behavior comes from supplied cancellation tokens and server lifecycle options.

Container listing and statistics are available on every Blob session. Both requests are
scoped to the database selected by Startup.

A failed dial causes `ConnectAsync` to throw `BlobClientException` with
`ProtocolErrorCode.ConnectionFailure` and the transport exception as its direct cause.
Caller cancellation propagates as `OperationCanceledException` (`BlobClientDialFailureTests`).

## Diagnostics

The client reports through one internal event source named for its assembly,
`Assimalign.Cohesion.Database.Blob.Client` (`src/Internal/EventSource/BlobClientEventSource.cs`).
Start and stop carry the `Transfers` keyword (`0x1`).

| Id | Event | Level | Keyword | Payload |
| --- | --- | --- | --- | --- |
| 1 | `TransferStart` | Verbose | `Transfers` | `database`, `operation` (`Upload`, `Download`, `Delete`, `GetProperties`, `List`, `ListContainers` or `GetContainerStatistics`), `container` (empty for `ListContainers`) |
| 2 | `TransferStop` | Verbose | `Transfers` | `database`, `operation`, `container`, `status` (`Success`, `Error` or `Cancelled`), `bytes` (the content an upload sent or a download received; zero otherwise and for a transfer that did not complete), `durationMilliseconds` |
| 3 | `TransferFailed` | Error | — | `database`, `operation`, `container`, `code` (the wire code; empty for an uncoded failure), `exceptionType`, `durationMilliseconds` |
| 4 | `ListCleanupFailed` | Warning | — | `database`, `container`, `code`, `exceptionType` |

**Every start has a stop** (the area's convention, `docs/resources/Database/DESIGN.md`,
"Diagnostics"), as `System.Net.Http`'s `RequestStart`/`RequestStop` pair: a failure writes event 3
and then `TransferStop` with `Error`; a cancellation (how a timeout surfaces, and how an abandoned
listing or download ends) writes `TransferStop` with `Cancelled` and no failure. Upload, delete,
properties and listing write their end from the `finally` of the private `ExecuteCoreAsync` every
one of them runs through, after a broken lease was returned; a listing whose consumer stops early
cancels its worker, whose transfer then stops `Cancelled`. A download starts in `DownloadAsync`:
until its stream opens, `DownloadAsync` writes the end from its `finally`; once it opened, the
download exchange's copy writes it from its own `finally`, which can be after `DownloadAsync`
returned the stream: `Success` with the received bytes when the last chunk is verified, `Error`
after event 3 when the copy fails (with the code the shared client gives it: its own for a coded
failure, `ProtocolViolation` for malformed frames, `Internal` otherwise), `Cancelled` when the
caller disposes the stream early or cancels it. Each failure is captured by an exception filter
that declines it and written once the throwing call unwound, so it reaches the caller unchanged.
As `RequestStop`, `TransferStop` is written only for a transfer whose `TransferStart` was written
(the download exchange carries that flag to its copy); event 3 is written either way. Its
`exceptionType` names the failure itself: the reader of a download's stream can get a malformed
frame's `ProtocolException` inside a `BlobClientException`.

Event 4 reports a failure the listing's cleanup swallows only when its consumer never saw it (it
stopped reading early): the failure the enumeration already surfaced, and the cancellation the
cleanup itself causes, are not written. It is a Warning, as the shared core's
`DownloadReleaseFailed` is: both are a fault a client cleanup hides.

Container names are identifiers and are written; blob names may be user data and are never
written, nor is any content. The server names the blob in some of its failure messages
(`Blob '…' does not exist.`, `Blob '…' already exists.`), so events 3 and 4 write the wire code and
the exception's type only, never the message (the area's failure rule); no redaction is needed,
and none is done. Timestamps are taken only while a listener takes the source, and the byte count
is read without boxing the result. No counters.

`BlobClientEventSourceTests` checks the name, the strict manifest, each member's transfer once (the
download's stop with its received bytes, and a refused download's failure followed by its `Error`
stop), an upload refused over an existing blob, a download abandoned before its first read and a
cancelled metadata read (each a `Cancelled` stop and no failure), a metadata read refused by the
client itself while a download holds the exchange (an empty code and `InvalidOperationException`,
then an `Error` stop), a failure whose start was not written (no stop), no blob name in any event,
and event 4 from a scripted listing whose worker fails after the consumer stopped taking items.

## Scope and verification

The process-crash cases (#1713) kill a fixture after it records committed content and flushes
unfinished upload pages. The parent uses Blob's linked test-only `CrashReopen` helper for the
actual database open (sharing/lock violations only, 30-second guard, 25 ms retry pacing), then
verifies committed bytes and absent unfinished content through both InMemory and loopback TCP.
No client or engine retry policy changes; failed production opens retain their coded error.

This package does not provision databases or containers, expose SQL commands, multiplex
requests, retry operations, resume content, introduce transport-specific convenience APIs,
or expose a buffered byte-array content API. Tests use `Connections.InMemory`, including
nonseekable content, interrupted uploads, cancellation in both directions, server errors,
scoping, pooling, and a file-backed transfer materially larger than a child process's managed heap.

Listings use a bounded typed enumeration with Blob-specific prefix and item-count checks.

## Blob exchanges

Materialized operations use `BlobExchange<TResult>`, derived from
`DatabaseProtocolExchange<TResult>`. Downloads use `BlobDownloadExchange`, derived from
`DatabaseStreamingExchange`. `BlobExchange` never calls
`MarkResponseComplete`, so every failed Blob exchange still discards its connection: a transfer
can leave unread frames even when its error code is `ExecutionFailure`.

## Duplex transport composition

`ConnectionFactory` accepts `IDuplexConnectionFactory`. The shared client reads and writes
framed bytes through the returned `IDuplexConnection`; the common `IConnection` root carries
identity, features and lifecycle only. TCP, InMemory and TLS-layered duplex factories satisfy
this contract. The pool owns each established connection and disposes it when discarded or
when the pool closes; transport disposal has signaled `ConnectionClosed` before it completes.

## Blob diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The
[Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Host transaction refusal evidence

For an upload to a missing container, `BlobClientException.Diagnostics` carries `CB01001`.
The `Error` frame carries the plain message and `ExecutionFailure`. The host transaction
retains the structured cause. An attempted commit reports `CB04001` and commits nothing.

## Debugger inspection (#1470)

Inspecting a connection or stream requires no transport work and never reads download content.

The private, read-only debugger views follow the
[Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md).

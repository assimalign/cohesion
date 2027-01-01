# Database.Protocol design

## Mechanism and model policy

This child root owns the frame envelope, shared payload primitives, startup and
authentication exchange, session lifecycle, error taxonomy, and version negotiation.
It has no model dependencies. As with Database.Language's TokenLexer,
QueryLanguageProfile and QueryParser, and Database.Types' Diagnostic, mechanism is shared while each model supplies
its own grammar: here that grammar is its message family and payload codecs.

The dependencies point from model policy toward the shared mechanism.

```mermaid
flowchart LR
    Sql["Database.Sql"] --> Core["Database.Protocol"]
    Kv["Database.KeyValuePair"] --> Core
    Blob["Database.Blob"] --> Core
    Docs["Database.Documents"] --> Core
    Graph["Database.Graph"] --> Core
    Client["Database.Client"] --> Core
```

Each model package owns its message identifiers, encode/decode routines, and exchange
ordering. Each model's Client package owns result materialization. Database.Client
owns pooling, handshake, framed exchanges, and connection health. Each model server
continues to own its accept loop and session state machine.

## Envelope and primitives

Every frame begins with a five-byte header. Header bytes 0–3 (bits 0–31) are the
unsigned 32-bit payload length in big-endian order, and byte 4 (bits 32–39) is the
unsigned 8-bit message type. The payload starts at byte 5, and the declared length
counts only those payload bytes, not the header. Payloads are limited to 16,777,216
bytes. Readers check the length before allocation, and memory follows from the bytes that
arrived, not from the declared length: a payload of up to 65,536 bytes gets a buffer of its
length, and a longer one starts there and grows to sixteen times the bytes received. Five bytes
from a peer that has not logged in therefore never cost more than 64 KiB. Only a borrowed payload
uses pooled buffers: the pool would hold the smaller buffers of a frame that the caller keeps while
the caller works on it. Readers require the entire declared payload, distinguish clean EOF between
frames from truncation, and reject oversized declarations. Every writer applies the same bound before
it writes anything (below). Framing imposes no logical-object buffering or transfer policy. The packet
view below shows the two fixed header fields.

```mermaid
packet-beta
0-31: "Payload length (u32, big-endian)"
32-39: "Message type (u8)"
```

`ProtocolPayload` provides signed i32/i64, unsigned u16, and strings encoded as
`i32 UTF8-byte-length + UTF8 bytes`. Invalid UTF-8 (including truncated sequences, overlong
encodings and surrogate code points), negative lengths and out-of-bounds reads fail
with ProtocolException. Codecs are direct span operations, with no reflection,
Microsoft.Extensions dependencies, serialization discovery, or generated runtime code.

## Numbering and the family seam

The endpoint selects the model before accept. Startup has no model discriminator.
A connection serves one model and one database throughout its lifetime. A client
must choose the endpoint for the family it speaks; the protocol cannot discover a
misconfigured endpoint without the deliberately deferred handshake discriminator.

| Identifier | Owner / meaning |
| --- | --- |
| 1 | Core: Startup |
| 2 | Core: Authenticate |
| 3 | Core: AuthenticateResponse |
| 4 | Core: Ready |
| 10 | Core: Error |
| 11 | Core: Ping |
| 12 | Core: Pong |
| 13 | Core: Terminate |
| 14 | Core: Diagnostics |
| 64–255 | Model family |

Different endpoints may assign the same byte differently. There is never a union of
families or a per-message registry lookup on one session.

`ProtocolMessageFamily` copies its identifier set, rejects duplicates and identifiers
outside the model range, and has no mutators. `ProtocolChannel` permanently binds one family to
one stream and validates incoming and outgoing identifiers against that family and
the core. Model server sessions create the channel exactly once. Client pools select
one family when composed and reject exchanges belonging to another family. Payload
interpretation belongs exclusively to that endpoint's model codec. Unknown identifiers
are protocol violations; session code reports Error(ProtocolViolation) and closes.

`ProtocolFrameReader.Create` and `ProtocolFrameWriter.Create` return the low-level
stream reader and writer, for diagnostics, framing tests and a server's at-capacity
rejection (one Error frame written before any session or channel exists). They
deliberately do not dispatch payloads or infer model semantics. Applications use
ProtocolChannel for their endpoint's validated exchange.

## Frame reader and writer types

`ProtocolFrameReader` and `ProtocolFrameWriter` are public abstract classes, not
interfaces: the Database area is concrete-first (`.claude/rules/database-area.md`).
Each has a variant set. The stream reader and writer behind `Create` encode the
envelope; every other leaf decorates one of them:

| Leaf | Assembly | Adds |
| --- | --- | --- |
| stream reader / writer (internal) | Database.Protocol | the envelope; on the reader, the declared-length bound |
| `ProtocolChannel`'s family reader / writer (private) | Database.Protocol | the family check in both directions |
| `ClientFrameReader` / `ClientFrameWriter` (internal) | Database.Client | a closed pipe's `InvalidOperationException` becomes `IOException` |
| Blob's error reader / frame writer (private) | Database.Blob.Client | closed pipes, and on the reader Error frames, become `DatabaseClientException` |

Because leaves live in three assemblies, the constructors are `protected`. The public
members (`ReadFrameAsync`, `WriteFrameAsync`, `FlushAsync`, `DisposeAsync`) are
non-virtual and call `protected abstract` cores (`ReadFrameCoreAsync`,
`WriteFrameCoreAsync`, `FlushCoreAsync`); `DisposeAsyncCore` is a `protected virtual`
lifecycle hook whose default does nothing, so a view over a shared reader or writer
(Blob's) does not override it. The `Create` factories replace the former
`ProtocolFraming` static class, the `Aes.Create()` shape.

**The writer's payload bound is the base's (owner decision 29 of 2026-10-06).** The public,
non-virtual `WriteFrameAsync` refuses a payload longer than
`ProtocolFrameHeader.MaxPayloadLength` with a `ProtocolException` before it calls the core
(rule 4: public members own argument validation), so every writer refuses an oversized payload
the same way and before anything reaches the transport: the stream writer, the channel's family
writer, the client decorators, and any leaf another assembly adds. Until then the check sat in
the stream writer's core, the one writer that encodes the envelope, which a leaf that did not
forward to it skipped. The bound now runs before every core, so the error order is fixed: **a
frame that fails both the bound and `ProtocolChannel`'s family check reports the bound**; a frame
that fails only the family check still reports the family. The bound is thrown by the call
itself, not through the returned task, as the channel's family check is. `ProtocolFramingTests` pins both
(`WriteFrame_OversizedPayload_EveryWriterShouldRefuseBeforeItsCore`,
`Channel_OversizedPayloadOutsideTheFamily_ShouldReportTheBoundFirst`). The reader's bound stays
in the stream reader's core, where the declared length is decoded. The other public members add
no check of their own.

## Diagnostics

The child root reports through one internal event source named for its assembly,
`Assimalign.Cohesion.Database.Protocol` (`src/Internal/EventSource/ProtocolEventSource.cs`): a
Verbose frame trace under the `Frames` keyword (`0x1`), so a tool takes it alone with
`dotnet-trace collect --providers Assimalign.Cohesion.Database.Protocol:0x1:5`. A frame carries its
message type and payload length, never its payload.
The protocol writes no failure events (a frame failure is its catcher's, below); the conventions
every Database source shares are in the area's
[`DESIGN.md`](../../../../docs/resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly).

| Id | Event | Level | Keyword | Payload |
| --- | --- | --- | --- | --- |
| 1 | `FrameRead` | Verbose | `Frames` | `messageType` (the `ProtocolMessageType` name, or its number for a model identifier), `payloadLength` |
| 2 | `FrameWritten` | Verbose | `Frames` | `messageType`, `payloadLength` |

**The stream leaves write the events, from their cores.** `ProtocolStreamFrameReader` and
`ProtocolStreamFrameWriter`, the leaves `Create` returns, are the only ones that touch the
transport, so they write `FrameRead` and `FrameWritten` at the end of `ReadFrameCoreAsync` and
`WriteFrameCoreAsync`. Every other leaf in the table above decorates a stream leaf through its
public member, so writing at every layer would report one wire frame two or three times (a
client's response passes the client decorator, the channel's family reader and the stream reader);
written in the stream cores, a frame is reported once, where it crosses the transport, and the
public bases carry no tracing and no check of their own type. A frame the channel's family check
refuses on read was still read from the transport and is reported; one it refuses on write never
reaches the transport and is not reported. An application's own leaf over another transport is not
traced. `FrameRead` follows a complete frame; the clean end of the stream writes nothing, and nor
does a truncated or oversized frame, which the core refuses. `FrameWritten` follows a completed
stream write, before an explicit writer flush; the stream may already have flushed on write.

**The trace allocates nothing while nobody takes it.** The stream cores are already asynchronous
methods. The trace adds no wrapper, task or allocation. A batch skips reading back its headers
while the event source is disabled. The public members return the core's task unchanged.
Ordinary writers avoid process-wide per-frame counter updates because shared atomics would
contend between sessions. Exact transport counters count only batched
writers' stream write calls and explicit flush calls, including failed attempts. Pool counters
cover batched writer buffers and borrowed payloads, excluding ordinary writers' temporary arrays.
Frame failures (`ProtocolException`) are not events here: the server
session or the client that catches one reports it, with its session or connection.

`ProtocolEventSourceTests` checks the name, the strict manifest, one event per frame through a
`ProtocolChannel` (and through a transport that completes asynchronously), nothing without the
keyword, and that the reader and writer allocate no more than their stream cores while nobody
listens (zero bytes per frame in Release). The allocation tests measure every call without an
await and fail if one did not complete synchronously, so the per-thread allocation count cannot
miss work that moved to another thread.

## Terminal close contract and TCP conformance (#1087)

### Bounded batches and borrowed payloads (#1539)

`ProtocolChannel` writes each frame immediately by default. The five model servers select
`batchWrites: true`. A batch groups frames of one answer into a stream write of at most
64 KiB, including headers. The number of rows in the batch depends on their sizes. A frame
that would overflow a batch starts the next one. A frame larger than 64 KiB uses several
writes, with its header and first payload bytes together. Its wire length and the 16 MiB
payload limit stay the same. There is no aggregate result cap. The separate
`ProtocolFrameWriter.CreateBatched` factory accepts both byte and frame bounds (defaults of
64 KiB and 32 frames), and writes a frame larger than its byte bound alone in one call.

A session flushes each message unless the model explicitly buffers it. A successful short
answer including statement Ready fits in one write. Key-Value and Blob flush at their own
completion frames. Errors, handshake steps, Pong and transfers with peer acknowledgments
have independent flushes. Before waiting for an incomplete `MoveNextAsync`, the session
flushes rows already available. If that fails it still awaits the move before disposing the
enumerator, preserving the delivery failure.

The session serializes writes, flushes and disposal and awaits transport backpressure.
The writer rents space on demand, starting at 256 bytes for a small frame and growing to
the batch bound. Each send clears its used bytes. A full batch can reuse the same buffer
within an answer. An explicit flush releases the rental before flushing the stream. Disposal
discards an unfinished batch and clears its occupied prefix. Each rental stays with the writer
until its I/O has ended, including on failure or cancellation. A `FrameWritten` event follows
the last successful write of each frame.
A failed batch write (including cancellation before copying any bytes) or standalone oversized
write faults the batched writer. Later writes and flushes throw IOException, since the accepted
frames may have been sent partially or not at all. Disposal still returns its cleared batch
without retrying or sending any subsequent frames. A separate flush failure after a successful
batch write does not fault it: complete frames were written, so a session can still attempt
its terminal notice after soft-stop cancellation of the final handshake flush (#1087).

`ReadFrameAsync` still returns owned memory. The optional `SupportsBorrowedPayloads` capability
and `ReadBorrowedFrameAsync` scope reader-owned pooled memory to a synchronous consume callback.
The existing optional operation now accepts that callback and returns whether a frame was read;
no separate public release seam or shipped friend grant is needed. A consumer decodes or copies
retained values within the callback. The reader clears and returns the rental in finally before
the read completes, including callback failures, so backpressure and idle connections retain no
payload rental. The stream reader and channel family reader support it; unsupported decorators
explicitly refuse it. Lengths are validated before renting, and only the declared slice is exposed.
The single read flow must be joined before disposal; no lock is held across transport I/O.

The source lazily publishes `transport-write-calls`, `transport-flush-calls` and
`pooled-buffers-in-use`. Backing values are maintained without a listener. The first two count
attempted Stream operations exactly, including failures; generic streams do not expose their
internal flush policy. For DuplexPipeStream each write also flushes, so the sum is the number
of pipe flush requests. Twenty small frames plus completion fit one transport write and one
explicit flush. Ownership, byte/count bounds, partial frames and
backpressured cancellation have deterministic tests in ProtocolBatchTests.

An ordinary writer sends a frame's header and payload in one WriteAsync. The stream may
flush on write (DuplexPipeStream does), so an explicit FlushAsync alone cannot group frames.
An ordinary writer rents contiguous storage for nonempty payloads and clears and returns it
after the write ends. Empty frames use its header buffer. DuplexPipeStream hides its
PipeWriter, so writing directly into GetMemory would require a new transport surface or a broader
pipe-based channel API. The contained stream writer retains that extra copy.

After a terminal Error, every model completes connection Output before disposal can abort the
transport send pump. A single ShutdownDrainTimeout budget covers write, flush, completion and
peer-input drain. After output completion, a separate TerminalDrainLinger (two seconds by default)
bounds the peer-close wait; an unread pooled notice does not consume the whole outer budget.
Both timer options are positive, finite and within the runtime timer range. Hard abort or expiry aborts blocked transport I/O, which teardown joins before
releasing its registrations and connection. Soft stop allows the shutdown notice to drain.
Over-capacity rejections use the same close sequence and remain tracked until disposal ends.
This is a server-side rule over the existing Connections contract.

Conformance includes the real client opening an absent database over TcpConnectionFactory and
TcpConnectionListener: at least 200 consecutive DatabaseNotFound errors for each of SQL, Graph,
Key-Value, Blob and Documents, with no Internal or ProtocolViolation substitution. SQL and
Key-Value also require 200 TCP cases each for UnsupportedVersion, AuthenticationFailed,
MaxSessions Unavailable, idle eviction and graceful-drain Unavailable. The unsupported-major
case uses the public protocol; typed clients exercise admission failures and queued notices.
Controlled transports cover blocked/cooperative writes, flush, output completion, deadline
abort, joining pending completion, and rejection cleanup for all five servers.

## Shared exchange and payloads

The shared handshake precedes every model-specific exchange, as shown here.

```mermaid
sequenceDiagram
    participant Client as "Client core"
    participant Server as "Model endpoint"
    Client->>Server: Startup(version, database, principal, capabilities)
    Server-->>Client: Authenticate
    Client->>Server: AuthenticateResponse
    Server-->>Client: Ready(version, capabilities)
    Note over Client,Server: Fixed endpoint family owns subsequent requests and results
    Client->>Server: Model request
    Server-->>Client: Model response messages
    Client->>Server: Ping
    Server-->>Client: Pong
    Client->>Server: Terminate
```

Startup is `u16 major + u16 minor + string database + string principal + u16 count + count * string name`. In its fixed
prefix, bytes 0–1 (bits 0–15) are the big-endian unsigned 16-bit major version, bytes
2–3 (bits 16–31) are the big-endian unsigned 16-bit minor version, and bytes 4–7
(bits 32–63) are the database string's nonnegative big-endian signed 32-bit UTF-8
byte length `N`. The `N` database bytes start at byte 8; the principal's nonnegative
big-endian signed 32-bit UTF-8 byte length follows at byte `8 + N`, followed by that
many principal bytes.
The packet view below shows the startup payload's fixed eight-byte prefix.

```mermaid
packet-beta
0-15: "Major version (u16, big-endian)"
16-31: "Minor version (u16, big-endian)"
32-63: "Database UTF-8 byte length N (nonnegative i32, big-endian)"
```

The payloads of Authenticate and AuthenticateResponse belong to the [login method](#login-methods).
Handshake Ready carries the version and capability list.
Ping, Pong, and Terminate have empty payloads. Error is `u16 code + string message`.
Codes are append-only: Internal=0, UnsupportedVersion=1, AuthenticationFailed=2,
NotAuthorized=3, DatabaseNotFound=4, ParseFailure=5, ExecutionFailure=6,
TransactionAborted=7, ProtocolViolation=8, Unavailable=9, ConnectionFailure=10. Statement failures can
leave a session ready; framing, handshake, or ordering violations terminate it.
`ConnectionFailure` is the one client-local code: the client core raises it when the transport
dial fails, and no server sends it (the client core reads an error frame that carries it as a
`ProtocolViolation`). It shares the taxonomy so a client exception carries one code
type, as SQLSTATE class 08 holds `08001` (`sqlclient_unable_to_establish_sqlconnection`), which
a client raises (PostgreSQL `src/backend/utils/errcodes.txt:108`; postgres_fdw raises it when it
cannot reach its remote server, `contrib/postgres_fdw/connection.c:661-666`).

### Login methods

The first Authenticate says how a client can log in.

- **Empty, from a server without passwords.** It asks for no method. The payload of the answer is
  evidence for the server's authenticator, which alone knows its form. It can be empty. The diagram
  above shows this login.
- **A list, from a server that accepts passwords.** It is `u16 count + count * string name` in the
  order that the server prefers: 1 to 16 names, each of 1 to 64 lowercase ASCII letters, digits and
  hyphens, and none twice. The client answers with `string method + data`.

| Method | Data |
| --- | --- |
| `application` | Evidence for the server's authenticator. The list has this name only when the server has one |
| `scram-sha-256` | The first message of SCRAM-SHA-256. The other three follow as whole payloads |

A login with a password has three more frames, as shown here.

```mermaid
sequenceDiagram
    participant Client as "Client core"
    participant Server as "Model endpoint"
    Client->>Server: Startup(version, database, principal, capabilities)
    Server-->>Client: Authenticate(methods)
    Client->>Server: AuthenticateResponse(scram-sha-256, client nonce)
    Server-->>Client: Authenticate(both nonces, salt, rounds)
    Client->>Server: AuthenticateResponse(client proof)
    Server-->>Client: Authenticate(server proof)
    Server-->>Client: Ready(version, capabilities)
```

The messages are the texts of RFC 5802 and RFC 7677, with these choices:

- **The name in the client's first message is empty and ignored.** Startup has it already.
- **There is no channel binding.** The server accepts the headers `n,,` and `y,,`. It refuses `p=`,
  an authorization identity and the mandatory extension `m=`.
- **A password has 600,000 to 10,000,000 rounds.** With fewer, a false server would get a proof that
  is cheap to try passwords against. With more, it would keep the client busy.
- **A password is its UTF-8 bytes.** The RFCs normalize it first
  ([why not here](../../Assimalign.Cohesion.Database/docs/DESIGN.md#passwords-of-principals)).

An empty answer to a list and a method that the server did not name are refused with
AuthenticationFailed, and the text names the methods. A malformed list, choice or nonce message is a
ProtocolViolation. Whatever is wrong with the client's proof is AuthenticationFailed, so the answer
does not say what was wrong.

`shared/Login` holds the codec of the methods (`LoginMethods`) and the messages and calculations of
the password login (`ScramSha256`). The client core and the five engines compile it. It is source
and no public type, because an application has no use for it.

## Version negotiation

All five models use protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The built-in families agree an empty list. An incompatible
version receives UnsupportedVersion before authentication. Incompatible encodings require a major version change. Additive
extensions use minor versions. TryNegotiate checks the major and the minimum supported
minor, then chooses the lower minor. The only supported version is 4.0.

Handshake Ready is `u16 major + u16 minor + u16 count + count * string name`.
Both lists contain at most 64 distinct names. Each name has 1 through 128 ASCII
characters drawn from lowercase letters, digits, dots and hyphens. The list in
Startup and the Ready payload each have a 16,384-byte limit. A missing count,
malformed name, duplicate, unsolicited agreement or trailing byte is a protocol
violation. A failed handshake closes the transport.

A custom family can declare capabilities named with its lowercase family prefix
and a dot. ProtocolChannel.Negotiate selects the intersection and SetAgreement
applies it once. The channel checks identifiers assigned to custom capabilities
against this agreement.

## Statement diagnostics

When a statement has warnings or errors, SQL and Graph send one bounded Diagnostics
frame immediately before Error, ResultComplete, CopyComplete or PathsComplete.
Blob and Key-Value send Diagnostics before coded failures. Documents carries its
statement diagnostics in Failure. A coded handshake refusal uses Diagnostics before
Error. Error carries the protocol category and plain detail. Clients preserve model
codes, severity, message and source locations in the diagnostic collection.

### Diagnostics payload

All numbers are big-endian. The payload is `i32 entryCount`, followed by entries:
`u8 severity + string code + string message + i32 start + i32 end + i32 line`.
Severity is Warning=1 or Error=2; other values are invalid. Both offsets are -1
for an unlocated diagnostic, otherwise 0 <= start <= end; end is exclusive and
line is one-based. Entry order is the producer's source order. The maximum is
4,096 entries and 1,048,576 encoded bytes. Counts, truncation, invalid strings,
invalid spans/lines, trailing bytes and size violations throw ProtocolException,
translated by the endpoint/client to ProtocolViolation. Outbound overflow follows the explicit prefix-and-notice policy below.

The server keeps up to 4,096 UTF-16 code units of each diagnostic message and each Error
message. It cuts before a split surrogate pair and appends ` [truncated]` to a shortened text.
The original error category stays on the Error frame.

Before sending any result or Error, the server checks the filtered Warning/Error list.
If it exceeds 4,096 entries or 1,048,576 encoded bytes, the server keeps the longest leading
prefix that fits with a final Warning, code CK07001. The notice counts toward both limits.
It states the retained count, original filtered count and omitted count. Once an entry does
not fit, the server omits it and every following entry, even if a later entry would fit.
A list of 4,097 small diagnostics keeps the first 4,095 and the notice. A failure sends one
Error. Success sends its result and normal completion with the bounded warning list.
Overflow alone never terminates the session or changes transaction state.
Malformed incoming diagnostic frames remain fatal protocol violations.

Null diagnostic codes and messages encode as zero-length strings; zero-length strings
decode as null. An empty diagnostic code is never a valid code. Unlocated offsets
remain null. Ready.Capabilities and Diagnostics.Entries reject null at construction
and through init/with assignment. Capability-name byte lengths are checked against
the 128-character ASCII bound before decoding or allocating a name string.

Protocol owns ProtocolDiagnostic and ProtocolDiagnosticSeverity with no Language
or Types reference. Servers translate their carrier; the shared client maps the
wire values into the existing DatabaseException.Diagnostics collection. Success
result objects expose the ProtocolDiagnostic values directly. Codecs use checked
span reads and static encoding, with no reflection or runtime discovery.

## Extending a model

Define a model-owned identifier enum, a single immutable family, codecs, and its
ordering rules. Bind that family at endpoint accept and client pool composition.
Use shared ProtocolPayload primitives where appropriate, and document the exact
wire payload in the owning model package. Add transport-independent conformance
coverage through Connections.InMemory and terminal-close coverage through loopback TCP.
Models do not add payload policy to this core.

ProtocolException is this child root's independent exception type. Servers translate
it to the shared wire taxonomy; the client core translates it to DatabaseClientException.
Transports remain outside this package and outside engine packages.

All model endpoints reject invalid shared payload strings; no model intentionally relies on
replacement decoding in ProtocolPayload.
SQL, Graph, KeyValuePair and Documents use it for model statement text and protocol identifiers.
Blob already uses a strict bounded metadata reader and uses this reader in its shared handshake.
Decoder failures become ProtocolException and the server sends fatal ProtocolViolation, then closes.

## Statement status

SQL Execute and CopyTo, Graph Execute and ExecutePaths, and Documents Execute and Command
end with Ready (4) after completion or a statement failure. Its two bytes report
transaction state (ASCII `I` idle, `T` active or `E` failed) and retained state (0 clean or
1 requires reset). Invalid payloads are protocol violations (CK07002). Ping, Pong
and terminal connection failures have no statement status.

Pool return rolls back active or failed transactions. SQL and Graph use Execute (64)
with ROLLBACK and an empty parameter list, then ResultComplete (67) with a zero
Int64. Documents uses Execute (64) with ROLLBACK and an empty JSON object, then
Complete (66) with two zero Int64 counts. The client checks Ready after cleanup
and reuses a connector only when it reports idle with no retained state.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.

## Debugger inspection convention

Protocol debugger views filter private framing/session machinery and project only reviewed public/protected names, versions, capability flags, already-materialized collections and relationships. They do not perform stream I/O, decode payloads, negotiate capabilities or materialize a new collection. Error/Exception subclasses and EventSource types remain excluded.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.

## Retained session reset (#1717)

The last statement Ready certifies both transaction state and retained session state. SQL reports
currval/lastval entries or timeout settings different from the session reset values; Graph and
Documents always report zero retained state. ProtocolMessageFamily declares ResetStatement
(SQL: DISCARD ALL; Graph/Documents: null). Pool return sends ROLLBACK only when needed, then
rechecks the new Ready before sending the declared reset only for retained state. Reuse requires
Idle plus zero retained state. A clean idle return performs no exchange. A failed, malformed or
timed-out reset discards the connector. The strict two-byte payload is covered by codec and scripted/live transport counters.

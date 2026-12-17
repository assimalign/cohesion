# Event Sources

Cohesion libraries report their runtime diagnostics — lifecycle events, failures, and counters —
through `System.Diagnostics.Tracing.EventSource`. Every event source is **internal** to the library
that raises it: there is no public diagnostics type to reference, call, or mock. What is public is each
source's **name**, and it is always the name of the assembly that raises it. This page is the list of
those names and the two ways to observe them.

The authoring rules are in [`.claude/rules/event-source.md`](../.claude/rules/event-source.md).

## Observing an event source

### From outside the process

The .NET diagnostic tools read event sources by name, with no application code:

```bash
# Events at Verbose (level 5) from one driver.
dotnet-trace collect --process-id <pid> --providers Assimalign.Cohesion.Connections.Tcp::5

# Counters from every Connections driver.
dotnet-counters monitor --process-id <pid> \
    --counters Assimalign.Cohesion.Connections.Tcp,Assimalign.Cohesion.Connections.Quic
```

`dotnet-monitor` and PerfView take the same names.

### Inside the process

`Assimalign.Cohesion.Logging.EventSource` forwards event sources into an `ILoggerFactory`. Each event
becomes one log entry whose category is the event source name — so the logger filter rules you already
write decide both what is logged and how verbosely each source is enabled:

```csharp
using ILoggerFactory loggerFactory = new LoggerFactoryBuilder()
    .AddProvider(new ConsoleLoggerProvider())
    .SetMinimumLevel(LogLevel.Information)
    .AddRule("Assimalign.Cohesion.Connections", LogLevel.Debug)
    .AddEventSourceForwarding()
    .Build();
```

The factory owns the forwarder: forwarding starts when the factory is built and stops when it is
disposed. Web entry-point builders (`CreateBuilder(args)`) forward the `Assimalign.Cohesion.Web.`
prefix and `Assimalign.Cohesion.Http.Connections` by default, unless opted out with
`EnableEventSourceForwarding = false` or an application forwarder is already registered. Nested/options
builders do not register default forwarding. To select other sources, register
`builder.Logging.AddEventSourceForwarding(options)` before Build. Listeners observe the whole process,
so concurrent entry points can duplicate events; use payload server IDs for attribution. To forward into a factory you
did not build, `loggerFactory.ForwardEventSources()` returns a forwarder that you dispose yourself.
Unscoped Local entry points without an application provider use the default console sink, with Debug enabled for routing.

Calling `AddEventSourceForwarding()` without options selects every source named
`Assimalign.Cohesion.*`; the Web entry-point default selects the narrower names above. A runtime
source is added by prefix (`new EventSourceForwardingOptions { Sources = { "System.Net.Security" } }`). The package's
[DESIGN.md](../libraries/Logging/Assimalign.Cohesion.Logging.EventSource/docs/DESIGN.md) has the level
mapping, the entry shape, and the failure model.

### NativeAOT

Sdk.Web enables EventSource support for NativeAOT when unset; an explicit false wins. Applications
using other SDKs must opt in:

```xml
<PropertyGroup>
    <EventSourceSupport>true</EventSourceSupport>
</PropertyGroup>
```

Without it, no tool or forwarder receives events. The libraries behave identically either way.
Sdk.Database keeps the .NET SDK default (owner decision, #1343 Q5, 2026-10-09).
The Database project templates set the property in generated executables so operators can attach.
Projects can remove that setting to opt out.

## Cohesion event sources

The Web catalog contains 24 sources, including `Web.Authentication.Certificate` and `Web.Routing`, with one row per
instrumented assembly. The [Web signal ownership table](resources/Web/DESIGN.md#diagnostic-signal-ownership)
explains when to use an event, a request span, a metric, or the HTTP access log.

| Event source (= assembly) | Events | Counters | Reference |
| --- | --- | --- | --- |
| `Assimalign.Cohesion.Connections` | Upgrade failed: a layered listener (a TLS listener, for example) closed a connection whose upgrade failed or timed out, and kept accepting | `current-upgrades`, `failed-upgrades` | [Connections DESIGN.md](../libraries/Connections/Assimalign.Cohesion.Connections/docs/DESIGN.md#the-layered-listeners-event-source) |
| `Assimalign.Cohesion.Connections.Tcp` | Listener bound/closed; queued connection skipped because its client reset it, or on Linux a network error was pending on it, before the accept (Verbose); accept backed off for want of descriptors or buffers, or on Unix for an error .NET does not name (Warning, at most once a second per listener); accepted connection closed because its socket could not be set up (Verbose); connection opened/closed; peer end-of-stream, back-pressure pause/resume, reset (Verbose); connection error | `current-connections`, `total-connections`, `connections-per-second` | [Tcp DESIGN.md](../libraries/Connections/Assimalign.Cohesion.Connections.Tcp/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Connections.Quic` | Listener bound/closed; connection opened/closed; stream opened/closed (Verbose); inbound handshake failed and dropped | `current-connections`, `total-connections`, `connections-per-second`, `current-streams`, `streams-per-second` | [Quic DESIGN.md](../libraries/Connections/Assimalign.Cohesion.Connections.Quic/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Connections.NamedPipes` | Listener bound/closed; connection opened/closed | `current-connections`, `total-connections`, `connections-per-second` | [NamedPipes DESIGN.md](../libraries/Connections/Assimalign.Cohesion.Connections.NamedPipes/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Connections.Udp` | Datagram connection opened (bind or connect)/closed | `current-connections`, `total-connections` | [Udp DESIGN.md](../libraries/Connections/Assimalign.Cohesion.Connections.Udp/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database` | Engine created, composed, dispose start/stop; engine dispose failed (Error); engine worker failed (per database, or a whole pass; Warning), recovered, loop faulted (Error), give-up failed (Error), pass start/stop and unfinished work (Verbose, `Workers`); worker lane delayed by a stuck admission slot or a capacity deferral (Warning, ID 35, at most once per second per database); disposal waiting for a running worker lane (Warning, ID 36, once per second per lane); database created, opened, dropped, closed; database operation failed (Error); database taken offline after a worker's failures persisted (Error); server started, stopped; server start failed (Error); server session negotiated (Verbose, `Sessions`), authenticated; session opened/closed (Verbose, `Sessions`); statement start/stop (Verbose, `Statements`); slow statement (Warning; `SlowStatementThresholdMs` argument, default 1000); statement failed (Error, by code and type); explicit transaction begun, committed, rolled back, aborted (Verbose, `Transactions`); commit failed (Error, by type); every stop carries its status. `StatementFailed` and `TransactionCommitFailed` are throttled to at most once per second per event, with `suppressedCount` on the next report. | `current-sessions` counts open sessions. `total-failed-statements` counts every failed statement that completes while the source is enabled at Error or a more verbose level, even if event 28 is suppressed. While the source is disabled, it neither observes nor counts statement failures. `total-failed-commits` counts every failed explicit commit with or without a listener. | [Database DESIGN.md](../resources/Database/Assimalign.Cohesion.Database/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Blob` | Server session accepted, closed (Verbose); connection rejected, handshake refused or timed out, protocol violation, session cleanup failed, sessions aborted at shutdown (Warning); session faulted (Error); database refused for a failing worker, engine refused, host transaction abort failed (Warning); transfer failed (Error, by code and type); EngineRootPermissionsTightened (Warning, ID 16, no keyword) names path, oldMode and newMode in octal once after a Unix root holding only engine data is tightened to 0700. Terminal drain timeouts report a throttled Warning. `SessionRejected`, `HandshakeRefused`, `HandshakeTimedOut`, `SessionProtocolViolation`, `DatabaseRefused`, `EngineRefused` and `TransferFailed` are throttled to at most once per second per event, with `suppressedCount` on the next report. | `current-server-sessions`, `total-server-sessions`, `total-rejected-sessions`, `total-terminal-drain-timeouts`, `total-refused-handshakes`, `total-handshake-timeouts`, `total-protocol-violations`, `total-database-refusals`, `total-engine-refusals`, `total-failed-transfers` | [Database.Blob DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Blob/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Blob.Client` | Transfer start/stop per upload, download, delete, properties and listing (Verbose, `Transfers`); transfer failed (Error, by code and type), then its stop with `Error`; every start has a stop with its status (`Success`, `Error`, `Cancelled`); listing cleanup failure the consumer never saw (Warning) | none | [Database.Blob.Client DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Blob.Client/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Client` | Connection opened, closed; failed to open (Error); broken (Warning); rented, returned (Verbose, `Pool`); exchange failed with a coded error (Verbose, by code and type); failed download's rental not returned (Warning) | `current-connections`, `current-rented-connections`, `connections-opened-per-second`, `total-connection-failures` | [Database.Client DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Client/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Documents` | Index recovery start/stop; wire session lifecycle (Verbose, `Sessions`), throttled Warning/Error failures with suppressed counts. IndexBuildBegan/IndexBuildEnded (Informational, Info opcode, IDs 15/16): database, objectId; end adds succeeded. Every begun build ends once, with true on publication or false on failure/cancellation/abandonment. PagesReclaimed (Informational, ID 17): database, objectId, pages, per nonempty committed batch of at most 64; zero batches suppressed. EngineRootPermissionsTightened (Warning, ID 18, no keyword) names path, oldMode and newMode in octal once after a Unix root holding only engine data is tightened to 0700. Terminal drain timeouts report a throttled Warning. | `current-server-sessions`, `total-server-sessions`, `total-rejected-sessions`, `total-terminal-drain-timeouts` | [Database.Documents DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Graph` | Server session accepted, closed (Verbose); connection rejected, handshake refused or timed out, protocol violation, session cleanup failed, sessions aborted at shutdown (Warning); session faulted (Error); index recovery start/stop when a database reopens, the stop with its status; wire statement failed to parse (Error, by code and type). IndexBuildBegan/IndexBuildEnded (Informational, Info opcode, IDs 16/17): database, objectId; end adds succeeded. Every begun build ends once, with true on publication or false on failure/cancellation/abandonment. PagesReclaimed (Informational, ID 18): database, objectId, pages, per nonempty committed batch of at most 64; zero batches suppressed. EngineRootPermissionsTightened (Warning, ID 19, no keyword) names path, oldMode and newMode in octal once after a Unix root holding only engine data is tightened to 0700. Terminal drain timeouts report a throttled Warning. Path phases report execute, encode and send timing. `SessionRejected`, `HandshakeRefused`, `HandshakeTimedOut`, `SessionProtocolViolation` and `StatementParseFailed` are throttled to at most once per second per event, with `suppressedCount` on the next report. | `current-server-sessions`, `total-server-sessions`, `total-rejected-sessions`, `total-terminal-drain-timeouts`, `path-execute-calls`, `path-execute-milliseconds`, `path-encode-calls`, `path-encode-milliseconds`, `path-send-calls`, `path-send-milliseconds`, `total-refused-handshakes`, `total-handshake-timeouts`, `total-protocol-violations`, `total-statement-parse-failures` | [Database.Graph DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Graph/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Documents.Client` | Query/command start and stop (Verbose, `Queries`); failures (Error, code and type), throttled once per second with suppressed count; no statement or document contents | none | [Documents.Client DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Documents.Client/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Graph.Client` | Query start/stop per query, execute and path query (Verbose, `Queries`), every start closed by a stop with its status (`Success`, `Error`, `Cancelled`); query failed (Error, by code and type); path rental release failed (Error, type only) and path decode completed (Verbose) | `path-decode-calls`, `path-decode-milliseconds`, `path-backpressure-waits` | [Database.Graph.Client DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Graph.Client/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Hosting` | Offline database found (Warning); reopen attempted, succeeded; reopen failed (Warning); reopen abandoned; reopen loop failed (Error); application built, starting, started, stopped; accepted application start failed after rollback (Error, ID 10; excludes caller cancellation and lifecycle rejection; one-second reporting budget); disposal failed (Error); admin endpoint failed (Error); observed database health degraded (Warning, ID 14) and restored (Informational, ID 15), once per condition transition, with reason `Open failed` for retained failed opens (empty cause/progress fields; clearing writes 17, including drop, absence or disposal), and reason `JournalAdmissionPaused:CK06006` while write admission is paused; held provisioning retains its code and detail (at most 4,096 UTF-16 code units including an ellipsis when truncated, without splitting surrogate pairs; the same bound applies to health description and data detail). `DevelopmentFilesPublished` (Informational, ID 16, `folderName` and `fileCount`), `DevelopmentFilesRemoved` (Informational, ID 17, `folderName`) and `DevelopmentFilesFailed` (Warning, ID 18, `operation`, `exceptionType` and `exceptionMessage` with paths removed) | none | [Database.Hosting DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Indexing` | B+Tree, posting and HNSW index creation and drop (Verbose, objectId is the physical index owner); writers purged at recovery; page split and root growth (Verbose, `Splits` keyword); format refusal, page corruption, split invariant violated (Error) | none | [Database.Indexing DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Indexing/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.KeyValuePair` | Server session accepted, closed (Verbose); connection rejected, handshake refused or timed out, protocol violation, session cleanup failed, sessions aborted at shutdown (Warning); session faulted and command parse failed (Error). IndexBuildBegan/IndexBuildEnded (Informational, Info opcode, IDs 13/14): database, objectId; end adds succeeded. Bootstrap ends once with its success/failure status. PagesReclaimed (Informational, ID 15): database, objectId, pages, per nonempty committed batch of at most 64; zero batches suppressed. EngineRootPermissionsTightened (Warning, ID 16, no keyword) names path, oldMode and newMode in octal once after a Unix root holding only engine data is tightened to 0700. Terminal drain timeouts report a throttled Warning. `SessionRejected`, `HandshakeRefused`, `HandshakeTimedOut`, `SessionProtocolViolation` and `StatementParseFailed` are throttled to at most once per second per event, with `suppressedCount` on the next report. | `current-server-sessions`, `total-server-sessions`, `total-rejected-sessions`, `total-statement-parse-failures`, `total-terminal-drain-timeouts`, `total-refused-handshakes`, `total-handshake-timeouts`, `total-protocol-violations` | [Database.KeyValuePair DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.KeyValuePair/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.KeyValuePair.Client` | Command start/stop (Verbose, `Commands`), every start closed by a stop with its status (`Success`, `Error`, `Cancelled`); command failed (Error, by code and type); observer hook failed (Warning); the SQL client's ids and payloads | none | [Database.KeyValuePair.Client DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.KeyValuePair.Client/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Protocol` | Frame read, frame written, once per wire frame (Verbose, `Frames`) | `transport-write-calls`, `transport-flush-calls`, `pooled-buffers-in-use` | [Database.Protocol DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Protocol/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Security` | Authentication succeeded, rejected (Verbose); authenticator failed (Error) | none | [Database.Security DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Security/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Sql` | Server session accepted, closed (Verbose); connection rejected, handshake refused or timed out, protocol violation, session cleanup failed, sessions aborted at shutdown (Warning); session faulted (Error); statement access path and records examined, DDL self-commit (Verbose, `Statements`); statement too complex (Warning); typed scalar, aggregate, type and cast registration, including built-ins (Verbose); provisioning Start/Stop and coded failure (IDs 13-15): an interrupted intent a Build's target does not match is discarded at open (start `Resume`, failure `CS03402`, stop `Restarted`, start `Replan`, stop `Discarded`), then Build's own trace runs; an in-process reopen discards a matching intent the same way and keeps the `CS03402` report; a classification mismatch during planning stops `Restarted` and continues under `Replan`; a no-target open emits none and sets no provisioning report; successful Verify clears a declared discard observation; inline apply failures use Kind `JointMigration` and `CS03402` before publication or `CS03403` for unconfirmed publication; a held declaration stops with outcome `Held` (ID 14), without a failure or deferred job; zero-operation reconciliation uses `Joint/Schema` with one progress position; joint job bound/completed for deferred, inline, empty-table and ApplySchemaAsync work, throttled progress (Verbose; Kind/Table/Position retain the first operation and rows restart at each table and phase), and coded failure (IDs 17-20; ID 19 outcomes `Applied`, `Error`, `Unconfirmed`; ID 20 `CS03402` before publication or `CS03403` for unconfirmed publication; cancellation reports `Error`/`CS03402`, and a cancelled-before-start job emits only ID 20 among job events); IDs 15 and 20 report the inner cause's exception type; imperative cancellation or timeout clears Provisioning, deferred failures stay sticky, and a rejected handoff keeps the producer's outcome; declared script applied (Informational, ID 21: engine, database, name, SHA-256; never body); table or index-owner reclamation TableReclamationStarted/TableReclamationCompleted (Informational, IDs 22/23: engine, database, retired table or physical index owner id; completed adds pages reclaimed in this process) and TableReclamationYielded to a due or pending checkpoint (Verbose, ID 26: engine, database, retired table or physical index owner id); a resource not released after a statement failure (Warning, ID 24) and a session's terminal drain deadline exceeded (Warning, ID 25). Pending space alone does not degrade health. IndexBuildBegan/IndexBuildEnded (Informational, Info opcode, IDs 27/28) pair once for every physical owner build, including schema provisioning, CREATE INDEX, TRUNCATE and rewrites: engineName, database, objectId; end adds succeeded (publication true, failure/cancellation/abandonment or unconfirmed publication false). PagesReclaimed (Informational, ID 29): engineName, database, objectId, pages, per nonempty committed batch of at most 32; zero batches suppressed; the hash join spill path has no events, payloads or counters of its own; EngineRootPermissionsTightened (Warning, ID 30, no keyword) names path, oldMode and newMode in octal once after a Unix root holding only engine data is tightened to 0700. `SessionRejected`, `HandshakeRefused`, `HandshakeTimedOut`, `SessionProtocolViolation` and `StatementTooComplex` are throttled to at most once per second per event, with `suppressedCount` on the next report. | `current-server-sessions`, `total-server-sessions`, `total-rejected-sessions`, `total-terminal-drain-timeouts`, `total-refused-handshakes`, `total-handshake-timeouts`, `total-protocol-violations`, `total-statement-complexity-refusals` | [Database.Sql DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Sql.Client` | Command start/stop (Verbose, `Commands`), every start closed by a stop with its status (`Success`, `Error`, `Cancelled`); command failed (Error, by code and type); observer hook failed (Warning) | none | [Database.Sql.Client DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Sql.Client/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Storage` | Storage created; recovery start/stop, the stop with its status; journal tail lost (Warning); checkpoint start/stop (`Checkpoints` keyword), the stop with its status; a refused checkpoint with the blocking bracket class, owner, physical sequence and refusal (`CheckpointBusy`, Verbose, `Checkpoints`, ID 19); the journal high-water mark at a checkpoint (`CheckpointJournalPeak`, Verbose, `Checkpoints`, ID 20); paced write-back (Verbose, `WriteBack`), group flush and missed group-commit window (Verbose, `GroupCommit`), dirty page evicted (Verbose, `BufferPool`); storage offline, commit unconfirmed, buffer pool exhausted, page checksum failed (Error); shutdown flush skipped (Warning); buffer pool resized; storage closed. Temporary physical-byte reservation/release (TempSpaceBytes, Verbose, ID 21, including SQL window partition rows, position indexes and frame scratch runs), quota, floor, oversized-record and unavailable-I/O refusal (including CK05005 and CK05006) (TempSpaceRefused, Verbose, code, ID 22), first temporary unavailability at startup or first failed use (TempSpaceUnavailable, Warning, code/exceptionType, ID 23) and validation failure (TempSpaceDamaged, Error, code, ID 24; failed-reader retries emit no damage event or counter) use the TempSpace keyword (0x10); callbacks run outside the accounting monitor. A recovered read-only format probe (#1744) raises no lifecycle, recovery, header-fallback or journal-tail event and leaves open/close, `current-storages` and page-read accounting untouched; a corrupt page it reads still raises page checksum failed. HeaderReadFallback (Warning, ID 18) records an accepted fallback to a surviving header. | `current-storages`, `checkpoints-per-second`, `journal-flushes-per-second`, `page-reads-per-second`, `page-writes-per-second`, `foreground-page-writes-per-second`, `group-commit-self-flushes-per-second`, `pre-images-spilled-per-second`, `current-temp-bytes`, `temp-pages-written-per-second`, `temp-refusals-per-second`, `temp-damage-per-second` | [Database.Storage DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Storage/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Database.Transactions` | Kernel transaction begun/committed/rolled back (Verbose, `Transactions` keyword); isolation level changed by `SET TRANSACTION` before the first data statement (Verbose, `Transactions` keyword, ID 20); lock wait start/stop (Verbose, `Locks` keyword); deadlock, slow lock wait (`SlowLockWaitThresholdMs` argument, 1000 ms default), lock wait still blocked at that threshold with its blockers, lock waits abandoned, commit record write failed, undo deferred, abort record lost, deferred checkpoint failed (Warning); commit unconfirmed (Error); deferred undo completed, recovery analyzed; deferred checkpoints and the blocking operation class and owner (`CheckpointBlocked`, Verbose, `Checkpoints`, IDs 15 and 21); a refused cross-thread checkpoint-lease disposal, which leaves admission unchanged (`CheckpointLeaseThreadMismatch`, Error, `Checkpoints`, ID 22); version-purge passes (Verbose, `Purge` keyword); journal admission paused/resumed, waits and refusals, and pending-pause failures (Verbose, `Checkpoints` keyword, IDs 23-26; process-unique episodeId on 23, 24 and 26) | `current-transactions` (snapshot pins excluded), `transactions-per-second`, `commits-per-second`, `rollbacks-per-second`, `total-deadlocks`, `lock-waits-per-second`, `journal-admission-pauses`, `journal-admission-waits`, `journal-admission-pause-milliseconds` (completed plus running episode time) | [Database.Transactions DESIGN.md](../resources/Database/Assimalign.Cohesion.Database.Transactions/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.DependencyInjection` | Provider built; call site built, service resolved, scope disposed, provider descriptors, resolver compiled (Verbose); resolver compilation failed | none | [DependencyInjection DESIGN.md](../libraries/DependencyInjection/Assimalign.Cohesion.DependencyInjection/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Http.Connections` | EndPointBound (Informational) reports the scheme, address and HTTP versions of each successfully bound transport. Transport rejections, HTTP/2 and HTTP/3 connection errors and stream resets, slow-reader aborts and client-caused response aborts are Warning, throttled per event with `suppressedCount`. | `rejected-requests`, `connection-errors`, `stream-resets`, `response-rate-aborts`, `response-aborts` | [Http.Connections DESIGN.md](../libraries/Http/Assimalign.Cohesion.Http.Connections/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Http.Proxy` | Destination failed (Warning, throttled, exception type and error code), exchange ended with a failure (Verbose), response streaming unavailable (Warning, once), buffered response too large (Warning, throttled), tunnel opened and closed with byte counts (Verbose) | `current-tunnels`, `destination-failures` | [Http.Proxy DESIGN.md](../libraries/Http/Assimalign.Cohesion.Http.Proxy/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Http.Sessions` | Store load/commit failures (type only, throttled) | `store-load-failures`, `store-commit-failures` | [Design](../libraries/Http/Assimalign.Cohesion.Http.Sessions/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Antiforgery` | RequestRejected and sanitized TokenUnprotectFailed (Verbose); RejectionAborted (Warning, at most once a second with suppressedCount); FormMalformed has no exception text | `rejected-requests` | [Antiforgery DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Antiforgery/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Authentication.Bearer` | TokenRejected (Verbose): bounded rejection reason, algorithm/key id and request correlation; no token or claims | `rejected-tokens` | [Bearer DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Authentication.Bearer/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Authentication.Certificate` | CertificateRejected (Verbose): NoCertificate on a required challenge or ValidationFailed from application mapping; no certificate identifiers. TLS trust/validity failures occur before HTTP and are unavailable to this handler | `rejected-certificates` | [Certificate DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Authentication.Certificate/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Authentication.Cookie` | TicketRejected (Verbose): bounded reason and sanitized unprotect exception metadata with request correlation | `rejected-tickets` | [Cookie DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Authentication.Cookie/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Authorization` | RequestDenied (Verbose): challenge/forbid outcome, route template, policy source, failed requirement type, schemes and request correlation | `challenged-requests`, `forbidden-requests` | [Authorization DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Authorization/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Caching` | ResponseNotStored (Verbose); EntryDeclined (Warning, throttled); no cache keys or tags | `declined-entries`; hit/miss counters omitted after benchmarking | [Caching DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Caching/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Compression` | Request decompression refused (Verbose); decompressed size exceeded or rejection aborted after response commit (Warning, throttled) | `decompression-limit-rejections` | [Compression DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Compression/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Cors` | Refused preflights and pass-through causes, with bounded origin and rejected header name (Verbose) | `rejected-preflights` | [Cors DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Cors/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Diagnostics` | Access-log file opened; write/flush/close failed (Error), retention failed, HTTP log entry dropped, client-address resolver failed (Warning); failures throttled | `failed-access-log-writes`, `dropped-http-log-entries` | [Diagnostics DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Diagnostics/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.ErrorHandling` | Application pipeline fault (Error), expected fault (Verbose), error-handler failure (Error), diagnostic-callback failure (Warning), peer-abandoned response (Verbose); client-caused and cancelled exchanges excluded from application-fault reporting | `total-faults`, `faults-per-second`, `aborted-responses` | [ErrorHandling DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.ErrorHandling/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Forms` | `FormLimitExceeded` reports the limit name and `FormMalformed` reports the exception type (Verbose). Both omit exception messages. Rejection after response commit is a throttled Warning. | `form-limit-rejections`, `malformed-forms` | [Forms DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Forms/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.ForwardedHeaders` | Forwarding stop reason, family and applied depth (Verbose); transport peer IP only for an untrusted peer at depth zero | `untrusted-forwarding`, `malformed-forwarding` | [ForwardedHeaders DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.ForwardedHeaders/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Health` | Health worsened (Warning), improved (Informational), thrown or timed-out check (Verbose) | `failed-checks` | [Health DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Health/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.HostFiltering` | Rejected effective host with bounded host component, reason and request id (Verbose) | `rejected-requests` | [HostFiltering DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.HostFiltering/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Hosting` | `DevelopmentFilesPublished` (Informational, ID 1, `folderName` and `fileCount`), `DevelopmentFilesRemoved` (Informational, ID 2, `folderName`) and `DevelopmentFilesFailed` (Warning, ID 3, `operation`, `exceptionType` and `exceptionMessage` with paths removed) | None | [Hosting DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Hosting/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Server` | Server lifecycle and failures, peer-ended connections (Verbose), refused response heads and telemetry listener failures (throttled), completion callback and isolation failures; process-unique serverId | `connection-faults`, `connection-cap-waits`, `refused-response-heads` | [Server DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Server/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Proxy` | Forward-proxy refusals: RequestRefused (Verbose) when no rule allows the host and port, or a refused IP literal is reached only through a wildcard, with reason, bounded host, port and request correlation; ConnectionRefused (Verbose) when every address a wildcard-allowed name resolves to is refused. No path, query or resolved address; forwarding and tunnel failures are Http.Proxy's | `refused-requests`, `refused-connections` | [Proxy DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Proxy/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.RateLimiting` | Rejected global or endpoint policy (Verbose); rejection after response commit (Warning, throttled); partition keys are never written | `rejected-requests` | [RateLimiting DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.RateLimiting/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.RequestTimeouts` | Timeout enforced (Warning, throttled) or ignored by downstream work (Verbose); armed interval and request correlation | `timed-out-requests`, `ignored-timeouts` | [RequestTimeouts DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.RequestTimeouts/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Routing` | RouteMapped (Verbose) reports the declared methods and normalized template of each route when the router is built. | none | [Routing DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Routing/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.SecurityHeaders` | Security policy staging skipped by read-only headers (Warning, throttled); excludes disabled endpoints and protocol takeovers | `unprotected-responses` | [SecurityHeaders DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.SecurityHeaders/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.Sessions` | SessionOrphaned (Verbose), SessionStateLost (modified orphans only, Warning, throttled); store failures belong to Http.Sessions | `orphaned-sessions`, `lost-sessions` | [Sessions DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.Sessions/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.StaticFiles` | WebRootMounted; WebRootUnavailable; TraversalRejected (Verbose); MountLookupFailed (Warning, type only, throttled) | `traversal-rejections`, `mount-lookup-failures` | [StaticFiles DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.StaticFiles/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Web.WebSockets` | HandshakeRejected, WebSocketOpened, WebSocketClosed, DrainCloseFailed (all Verbose) | `current-websockets`, `total-websockets`, `rejected-handshakes` | [WebSockets DESIGN.md](../resources/Web/Assimalign.Cohesion.Web.WebSockets/docs/DESIGN.md#diagnostics) |

Deliberately not instrumented: `Connections.InMemory` (a test driver) and `Connections.Security` (TLS
handshakes are already reported by the runtime's `System.Net.Security` source, and a handshake that
fails on a TLS-layered listener is reported by `Assimalign.Cohesion.Connections`, which owns the
listener that closes the connection).

HTTP transport rejections and protocol errors belong to `Assimalign.Cohesion.Http.Connections`
(#1300), including requests rejected before Web dispatch and therefore absent from a Web request
span. Its Meter and EventSource complement Web.Server's request signals; connection lifecycle
and connection counts remain with the Connections drivers.

SQL membership and recursive CTE spools use the Database.Storage counters `current-temp-bytes`
and `temp-pages-written-per-second`. For one execution, EXPLAIN ANALYZE reports
`spilled_bytes`, `spill_partitions` and `spill_passes` on the subquery or recursive union
that wrote to temp. An ordered comparison reduced entirely in memory has no spill detail.

### Web assemblies deliberately left uninstrumented

These 13 entries cover Web assemblies and framework producer shells without an event source.
The original scope decisions are in
[Web event-source scope §6](programs/WEB_EVENT_SOURCES_SCOPE.md#6-no-source-and-why).

| Assembly or framework project | Why it has no source |
| --- | --- |
| `Assimalign.Cohesion.Web` | Contracts and pure pipeline helpers have no runtime state, loop or swallowed failure; the root must not claim every Web package's signals. |
| `Assimalign.Cohesion.Web.Testing` | A shipped test harness, like Connections.InMemory, rather than a runtime component; it receives no access to internal sources. |
| `Assimalign.Cohesion.Web.Api` | Binding failures are visible client-driven 400s in access logs and request metrics; the signal does not justify a new public rejection API. |
| `Assimalign.Cohesion.Web.OpenApi` | Build failures reach the boundary and are not cached; first-route-wins is documented and the package is development-facing. |
| `Assimalign.Cohesion.Web.Validation` | A 400 is the intended client outcome, and validation errors echo user input. |
| `Assimalign.Cohesion.Web.Serialization` | A registry without lifecycle: faults throw and failed negotiation returns false for the caller's 406. |
| `Assimalign.Cohesion.Web.Query` | Outcomes are visible client-driven protocol statuses (400, 415, 406, 304, 412), with nothing swallowed. |
| `Assimalign.Cohesion.Web.ProblemDetails` | A payload library without lifecycle; deterministic degradation serves last-chance error handling. |
| `Assimalign.Cohesion.Web.Authentication` | Handlers own failure decisions and their sources; dispatcher counts would be inexact because Authorization re-enters per scheme. |
| `Assimalign.Cohesion.Web.Rewrite` | Loops and regex timeouts throw to the boundary, while redirects are configured answers. |
| `Assimalign.Cohesion.Web.HttpsPolicy` | Redirect rates are visible by route in request metrics; a source cannot reliably diagnose loops caused by absent forwarded-header middleware. |
| `Assimalign.Cohesion.Web.CookiePolicy` | Applications observe drops through `OnRejected`; consent drops and default `Upgrade` repairs are intended policy outcomes. |
| `Assimalign.Cohesion.Web.Refs` / `Assimalign.Cohesion.Web.Runtime` | Framework producer shells that compile nothing. |

### Database assemblies deliberately left uninstrumented

Database providers are listed under [Cohesion event sources](#cohesion-event-sources). The
[area design](resources/Database/DESIGN.md#diagnostics-one-event-source-per-assembly) records which
assembly reports a failure that crosses a project boundary.

- Types, language and execution assemblies provide values, parsers and request/result contracts.
  A parse failure is reported at the session or model boundary that handles it.
- Each model's Protocol assembly defines its wire messages and codecs. Database.Protocol
  observes frames at the stream boundary. Database.Tcp configures listeners that Connections.Tcp
  reports. Database.Embedded composes engines whose owning sources report them.
- Database.Sql.Schema compiles, validates and plans schema changes. Its serializer file helpers
  propagate I/O and cancellation to the caller. Database.Sql reports application of the schema.
  SDK tasks report to the MSBuild log and Database.Testing surfaces failures to its test caller.

Catalog and storage adapters live in the five model assemblies. They rely on Database.Storage
for I/O diagnostics. Skipping a reclaimed MVCC version is an expected read outcome.

## Traces and metrics

Where a library emits OpenTelemetry traces and metrics, it does so through the BCL's
`System.Diagnostics.ActivitySource` and `System.Diagnostics.Metrics.Meter`, and the naming rule is
the same: both are named for the assembly that emits them, so one name enables both. Subscribe in
process with an `ActivityListener` and a `MeterListener` (an OpenTelemetry SDK registers the same
names); out of process, `dotnet-counters` reads a meter by name. The forwarder above handles event
sources only.

| Assembly (same-named `ActivitySource` and/or `Meter`) | Traces | Metrics | Reference |
| --- | --- | --- | --- |
| `Assimalign.Cohesion.Web.Server` | One `Server` span per HTTP request, parented to the caller's `traceparent` | `http.server.request.duration`, `http.server.active_requests` | [Request telemetry](../resources/Web/Assimalign.Cohesion.Web.Server/docs/DESIGN.md#server-telemetry-1064); [same-named EventSource for server diagnostics](../resources/Web/Assimalign.Cohesion.Web.Server/docs/DESIGN.md#diagnostics) |
| `Assimalign.Cohesion.Http.Connections` | None | `cohesion.http.server.rejected_requests`, `cohesion.http.server.protocol_errors`, `cohesion.http.server.response_rate_aborts`, `cohesion.http.server.response_aborts` | [Http.Connections DESIGN.md](../libraries/Http/Assimalign.Cohesion.Http.Connections/docs/DESIGN.md#meter-instruments) |

Web event sources report operator events and exact attribution counters, rather than duplicating
request counts or spans with per-request start/stop events. The [Web signal ownership table](resources/Web/DESIGN.md#diagnostic-signal-ownership)
also distinguishes transport rejections from requests that reached Web middleware. EventSource
forwarding carries events into configured sinks; it does not forward counters or Meter instruments.

## Not yet conforming

These sources predate the convention. Their names will change when they are brought into line, so do
not build tooling against them.

| Assembly | Current name | Problem | Tracked by |
| --- | --- | --- | --- |
| `Assimalign.Cohesion.Resilience` | `AssimalignCohesionResilience` | Concatenated name; public constructor; no events. | #1038 |
| `Assimalign.Cohesion.Resilience.Retry` | *(empty)* | Empty name; an event method that writes nothing. | #1038 |
| `Assimalign.Cohesion.Resilience.Timeout` | `Assimalign.Cohesion.Resilience.TimeoutResilienceEventSource` | Type name in the source name; no events. | #1038 |

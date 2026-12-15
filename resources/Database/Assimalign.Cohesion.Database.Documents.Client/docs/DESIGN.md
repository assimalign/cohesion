# Documents client design

The JSON parameter encoder writes a `JsonElement` array as JSON. It checks
every entry, including unused parameters, before sending the request.
CLR arrays and `DatabaseVector` produce `CD02008`. Other unsupported CLR
values such as `List<int>` raise `ArgumentException`. The connection stays
available for the next statement.

A runtime stack refusal crosses TCP as CD05021/ExecutionFailure. The failed statement leaves the
connection open, and the exact authenticated server session accepts the next query (#1803).

## Savepoint lifecycle conformance (#1726, XT-5)

Explicit wire lifecycle probes require canceled-before-dispatch controls to take no kernel admission;
the shared client breaks the canceled exchange and aborts its transport (#1789), so root rollback
and scope cleanup complete before the caller disposes the lease. The prior expectation that the
transaction remains active until lease return is superseded by immediate transport teardown. They also require
offline storage to outrank CK04009 with a complete Ready E exchange, and session/database close to
drain a physically admitted control on both transports.

The shared failure schedule now checks index erase/clear, memory before/after restoration and
three physical undo brackets on both transports. A failed undo returns CK04009 and Ready E;
retry or whole rollback is followed by exact committed rows. A fenced pool return clears the
same authenticated session's names and effects. Progress-counted, non-parallel stress returns
or drops/cancels a connection inside an admitted undo and verifies root rollback, pool-slot release
and exact next-lease contents. Failed unknown-name controls retain the ordinary model policy.

Wire conformance also checks outer recovery at every stage, every fenced command family,
corruption during undo, and disposed/offline precedence. Ready checks require the exact expected
letter; teardown stress keeps undo blocked until the server lifetime cancellation is recorded.
Pool reset fails before memory restoration and must invoke restoration again before re-leasing.

## Named savepoint wire conformance (#1726, XT-4)

The existing Execute exchange carries SAVEPOINT, RELEASE and ROLLBACK TO; no capability,
control frame, protocol version, client API or result shape is added. InMemory and TCP tests
exercise duplicate names, nested release/undo, repeated rollback to the retained target, work
continued after undo and root commit, peer isolation and the model's failure rule. CK04012 and
CK04013 remain structured diagnostics. An active savepoint transaction returned to the pool
is rolled back; tests rent the exact authenticated server session again and prove the old name
and uncommitted rows are absent. Faulted partial undo uses existing Ready E and pool rollback.
Recorded-adapter I/O failures and second-batch physical undo failures are statement errors. Both InMemory and TCP retain the connection, report CK04009 followed by Ready E, and support retry of the target or whole rollback with exact committed contents.

## Array-posting NativeAOT guard (#1530)

The engine-linked NativeAOT consumer additionally exercises the catalog's typed DISTINCT array
descriptor, WHEN filter, v3 metadata round trip and delete rollback. Posting checks open a snapshot
after rollback; a committed-delete negative control uses the same check to prove it detects a
deletion that survived transaction end. Leading array definitions keep IncludeMissing false.
These are catalog checks;
the client API and wire contract do not change. OQL array-index DDL and planning follow in OQ-I2.

## Window wire conformance (#1805)

Ranking, navigation, value functions and aggregate frames travel as ordinary OQL over InMemory
and TCP. Results use the existing typed headers and JSON cells. Both transports exercise fractional RANGE offsets, GROUPS with EXCLUDE, null treatment and reuse of the same connection after a located ordering-arity refusal. The NativeAOT
consumer executes window queries and EXPLAIN on both transports.

## Aggregate wire conformance (#1729, OQ-G1)

ALL/DISTINCT arguments and ARRAY_AGG, BOOL_AND, BOOL_OR, aggregate EVERY, STDDEV and VARIANCE
use ordinary OQL text and existing JSON result cells. Empty aggregates retain Json, Boolean or
Decimal headers; COUNT remains Int64. DocumentAggregateWireTests verifies grouped/ungrouped
values, HAVING, ordering, EXPLAIN detail, NULL/MISSING, sample singleton zero and located
syntax/context/overflow/budget diagnostics over InMemory and TCP. Budget failure aborts explicit
work; rollback permits reuse of the connection. The NativeAOT sample exercises all six names
and quantifiers on both transports. Source/group staging now shares the statement counter (#1753); aggregate-span fixtures admit source retention before testing the aggregate limit. The 32 MiB response fixtures explicitly allow 256 MiB of statement retention while retaining their existing 8 MiB formatter allocation assertion. No client API, capability, codec, frame or version changes.

## Subquery wire conformance (#1731, OQ-Q1)

Expression SELECT arrays, EXISTS and IN (SELECT RAW ...) use ordinary JSON cells over InMemory
and TCP. DocumentSubqueryWireTests checks RAW/object arrays, membership, empty EXISTS, lazy
failure suppression, EXPLAIN cache policy, lexical correlation and connection reuse.
OQ-Q3 additionally exercises correlated expression/FROM sources, SET/VALUES and INSERT SELECT,
self-referencing UPDATE/DELETE predicates, staged statement-start RETURNING reads and located CD05020
work refusal on InMemory and TCP. The NativeAOT guard checks correlation and mutation snapshot
semantics on both transports. There is no new client API, frame, capability or version.
Overdeep subquery projections return located CD05015 before the formatter on both transports,
including the named wrapper; the same connection then successfully reads another result.
The existing NativeAOT consumer checks arrays, EXISTS, IN and lazy conditional behavior on both
transports. The NativeAOT consumer also checks located depth refusals, constructor failure
order and RAW depth boundaries while preserving connection reuse. No client public API,
frame, capability or version changes are needed.

## Comprehension wire conformance (#1728)

ARRAY/FIRST use the existing OQL request text, JSON result cells and MISSING bitmap on InMemory
and TCP. DocumentComprehensionWireTests cover nested scope, unknown inputs, mapped MISSING,
UPDATE RETURNING and statement rollback on scalar failure or retained-array budget exhaustion.
No client API, frame, capability or format change is required. The NativeAOT consumer exercises
both operators, registered arguments and RETURNING on both transports.

## Terminal TCP conformance (#1087)

The real DocumentClient and model server run missing-database handshakes on InMemory and
loopback TCP for at least one second and 200 consecutive coded refusals per transport. The
tests assert DatabaseNotFound and reuse a one-slot pool to expose leaked failed rentals.

## Set-operation wire conformance (#1803, OQ-S1 and OQ-S2)

UNION/INTERSECT/EXCEPT [ALL] use existing OQL text, ResultHeader, Document and Complete messages. T3-30 chooses
one `value` column for all RAW/VALUE operands, typed columns for identical ordered named
projections, and whole-document mode with one `document` Json column otherwise. Named MISSING
members retain omission and typed rows retain the existing missing bitmap. No codec, frame,
negotiated capability, protocol version or client API changes are required. Compound ordering
and paging operate on result values before formatting.

DocumentSetOperationWireTests exercises equality, NULL/MISSING, numeric widening, heterogeneous
arity/modes, operand and compound pages, LIMIT 0, EXPLAIN operands and located CD01037/CD01038
refusals over InMemory and TCP. Memory/work refusals retain CD05018/CD05020; rollback and a
subsequent query prove connection reuse. The NativeAOT consumer checks headers, value equality,
pages, multiset counts, expression arrays, derived FROM and INSERT/UPSERT SELECT on both transports.
The deterministic engine oracle also runs its first 16 trials for each RAW/whole-document/typed-column
and ALL/distinct/operator combination over TCP (288 comparisons). Matching named projections exercise typed
headers; Json cells preserve first representatives' member order and numeric scale, while numeric
cells compare by value. A fixed typed-column trial pins which left and right rows supply the cells
through Json text and Decimal scale (3.00 and 4.50) over TCP.

Compounds execute as expression arrays, derived rows and INSERT/UPSERT sources, including correlated
operands. Whole-document rows are unwrapped directly in nested positions; heterogeneous DML sources
bind KEY/VALUE members by name and stage all rows before writes.

## Ordering wire conformance (#1730, #1632)

InMemory and TCP tests execute every ASC/DESC NULLS combination over mixed values and MISSING,
including aliases, multiple keys and paging. INCLUDE MISSING catalog rendering and EXPLAIN
eligibility, consumed=True and sort=elided travel in existing rows. Ordered cursor pages match
the forced-sort control across complete duplicate prefixes and residual rejections on both
transports; dynamic projections preserve full-result type inference. The NativeAOT sample checks
selected consumption and LIMIT/OFFSET execution. No client API, capability, codec or frame changes.

The 16 KiB tie-bucket refusal fixture seeds its index under the normal build grant, then
reopens the same file set at 16 KiB before testing query refusal and explicit rollback (#1808).

## Contract-only dependencies

Direct references are Database.Client, Documents.Protocol, Database.Types, Database.Protocol, Database.Execution and Connections. Wire contracts live in each model Protocol assembly, shared by client and engine. This client has no engine, area-root, storage, transaction, indexing, model parser or schema reference. Cache.Client remains an empty placeholder. Engine-free trimming and NativeAOT coverage lives in Database.Client/samples/Assimalign.Cohesion.Database.Client.AotSample.

## Client exception ownership

`DocumentClientException` derives directly from `System.Exception`. It preserves constructors, wire codes, inner exception and connection-usability behavior. Its locally declared Diagnostics is never null: explicit diagnostics are defensively copied into a read-only snapshot, stably ordered by offset with unlocated entries last. SQL and Graph wrappers copy from DatabaseClientException or their own nested client exception. Documents retains its explicit diagnostics parameter and returns an empty collection when none was supplied. Engine-side DatabaseException remains in the area root; catching it intentionally no longer catches remote client failures.

## MERGE wire conformance (#1804)

Lookup and key-equality ANSI MERGE use the existing OQL request and result frames. On InMemory
and TCP, DocumentMergeWireTests checks EXPLAIN operators, affected counts, RETURNING images and
versions, and connection reuse after CD01046/ExecutionFailure. The NativeAOT consumer checks
canonical rendering, EXPLAIN, the DELETE pre-image and count, and the absence of the deleted document.

## Key join wire results (#1732)

INNER/LEFT document-key JOIN and NEST use existing request text, JSON result cells and MISSING
bits. DocumentKeyJoinWireTests checks per-source metadata, synthetic and qualified stars, correlated
joins, unknown-key NEST arrays, EXPLAIN and located CD00010/CD01035/CD02028 refusals over InMemory
and TCP. The generated implicit-alias corpus additionally compares 48 result-and-write digests per transport
over SELECT and every DML form, including RETURNING, with and without unrelated subqueries
and with scan/indexed self-named-field fixtures (#1767). The NativeAOT consumer exercises both
transports. No client API, capability, frame or version
changes are needed; ordinary RAW numeric roots keep their existing JSON value shape.

## FROM source results (#1731, OQ-Q2)

Derived and uncorrelated expression FROM sources use the existing row/document frames on
InMemory and TCP. Aliased stars wrap the source value under its alias; RAW source projections
preserve mixed JSON kinds. META on a source without stored identity returns NULL. EXPLAIN
includes DerivedSource/ExpressionSource and child plans. CD00015/CD01033 preserve their
structured identity and leave an autocommit connection reusable. The NativeAOT guard exercises
both source forms, mixed values, empty MISSING, star, metadata and EXPLAIN on both transports.

## Intent and dependencies

The client makes the existing database-bound document session available over its model protocol.
It owns OQL and document exchanges, while `Database.Client` owns dialing, authentication,
pool limits, leases, cancellation and evidence for connection reuse. The model assembly owns
the codecs, so there is one definition of the wire vocabulary. No new public interface or
cross-assembly friend grant is required.

| Package | Responsibility |
| --- | --- |
| `Database.Documents.Client` | Sealed client, connection, result types and diagnostic exception |
| `Database.Client` | Shared client and authenticated connection pool |
| `Database.Documents.Protocol | Server, engine, document value types and model codecs |
| `Database.Protocol` | Family-bound frame reader/writer and handshake |
| `Database.Types` | Column types and structured diagnostics |
| `Connections` | Transport contracts; the consumer supplies a concrete driver |

```mermaid
flowchart LR
    Client["Documents.Client"] --> Core["Database.Client"]
    Client --> Model["Database.Documents.Protocol"]
    Client --> Types["Database.Types"]
    Core --> Protocol["Database.Protocol"]
    Model --> Protocol
    Core --> Connections["Connections"]
```

SELECT lists arrive as objects in projection order. SELECT VALUE/RAW uses the existing
whole-value header mode and exposes a single `value` column and its JSON values in Documents.
LIMIT/OFFSET use the ordinary JSON parameter path; Complete counts only the returned Document
frames, while query AffectedCount stays -1. Empty pages retain headers, IsDocumentQuery and static
function column types. CD00007 survives parse or plan failure at the operand and keeps the session
reusable. Both transports and the NativeAOT guard exercise paging.
DISTINCT completion counts follow duplicate removal; object/array constructors need no codec
extension. A lone SELECT * preserves stored bytes on the wire, including scalar roots.
With UNNEST, the same whole-document mode instead carries synthetic objects keyed by FROM
and array variable names; MISSING LEFT bindings are omitted, actual null elements remain null.
Array expansion, grouped Int64 counts, ANY/SOME/EVERY and array IN use the ordinary query
exchange, without new messages or format versions. The advertised-clause test exercises
grouped UNNEST and ANY on both transports; the AOT consumer covers these shapes too.
Array-index DDL and matching ANY/UNNEST plans (#1530) use these same messages. Wire probes and
the AOT consumer verify IndexSeek EXPLAIN, same-element residuals, repeated UNNEST rows and
located restricted-WHEN failures with connection reuse; no codec or protocol version changes.
VALUE/RAW MISSING becomes NULL during engine projection, before DISTINCT and projected ordering,
so embedded and wire rows agree on IsMissing=false and completion counts. Embedded MISSING
object members remain omitted and MISSING array elements become NULL.
GetBytes preserves exact bare-frame JSON bytes (a lone SELECT/RETURNING *, or VALUE/RAW). Named string
columns return unquoted UTF-8 and named NULL/MISSING columns return empty bytes, matching the engine.
Constructed and bare scalar rows use the engine's RFC 8259 encoder, retaining non-ASCII,
HTML-sensitive characters and U+2028/U+2029 as UTF-8 while escaping quotes, backslashes and controls.

## Exchange and result ownership

Every rental supports one active exchange. Requests capture parameter and content bytes before
their first await. The server enters `DocumentDatabaseSession.ExecuteStatementAsync` internally;
its typed execution traces through the root exactly once. Queries materialize both in the engine
and in the client. The server writes a header, then one bounded row or document at a time,
then Complete; its formatter retains one encoded frame. Each value must fit the shared 16 MiB
frame limit; engine and client materialization still depend on query size. Additional server
response memory is bounded only when the transport applies backpressure, as default TCP does.
InMemory disables output-pipe backpressure: queued bytes grow with the result if its reader
stops reading. Bounded InMemory output is a Connections follow-up; the
[server streaming design](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#exchange-boundaries-and-json)
records the formatter's bound and this transport constraint.

The following exchange shows the common lifecycle and both OQL result shapes. Commands share
the same ready loop and terminal completion/error rules.

```mermaid
sequenceDiagram
    participant App as "Consumer"
    participant Client as "DocumentConnection"
    participant Server as "DocumentDatabaseServer"
    participant Session as "DocumentDatabaseSession"
    App->>Client: Connect through shared pool
    Client->>Server: Startup with database and principal
    Server-->>Client: Authenticate
    Client->>Server: AuthenticateResponse
    Server-->>Client: Ready
    App->>Client: QueryAsync
    Client->>Server: Execute with OQL and JSON parameters
    Server->>Session: Internal ExecuteStatementAsync
    Session-->>Server: DatabaseResult or DatabaseResultSet
    alt Successful query
        Server-->>Client: ResultHeader with columns and whole-document flag
        loop Each result
        Server-->>Client: Document (source value or projected object)
        end
        Server-->>Client: Complete with result and affected counts
        Client-->>App: Owned DocumentResultSet
    else Rejected statement
        Server-->>Client: Failure with code and diagnostics
        Client-->>App: DocumentClientException
    end
    App->>Client: Dispose rental
    Client->>Client: Return healthy session to shared pool
```

`DocumentResultSet` exposes ordinal/name-indexed rows, columns and `AffectedCount`. Queries use
`-1` for read-only queries; collection and index DDL use zero. INSERT uses the inserted-document count and emits
Document frames only with RETURNING. UPSERT uses the written-document count for inserts and complete replacements,
with fresh versions and the same MISSING validation as INSERT. Repeated keys fail the whole
statement with CD03012; invalid keys use CD02008. Both preserve the connection. EXPLAIN UPSERT
describes Upsert/UpsertSelect without writing. DELETE uses the deleted-document count, including zero, and likewise
emits only Complete without RETURNING. UPDATE uses the matched-document count, including byte-identical rewrites
and no-op UNSET, with fresh versions for every match. SET and UNSET preserve the engine's
nested-path, array-index, MISSING and atomicity rules. Invalid paths return ExecutionFailure
with CD02016 and leave the connection reusable. EXPLAIN UPDATE describes its access path
without writing. DELETE's scan/seek selection, full-predicate filtering and rollback behavior
are the embedded engine's. EXPLAIN DELETE includes its chosen access without mutating.
Duplicate keys preserve CD03012 as ExecutionFailure and the next statement can reuse the
session. The advertised-clause suite covers VALUES, UPSERT, SELECT, UPDATE, UNSET, DELETE and META.
The advertised-predicate corpus also covers IN, BETWEEN, LIKE, searched/simple
CASE, grouped CASE and CASE under SUM over InMemory and TCP. It preserves embedded rows,
MISSING versus NULL, CD02013 and reuse after a malformed LIKE pattern.
`CREATE COLLECTION [IF NOT EXISTS]` and
`DROP COLLECTION [IF EXISTS]` use the existing Execute exchange and retain collection ownership
and conditional no-op semantics. A schema-owned drop returns ExecutionFailure (6), and the
connection remains usable. `IsDocumentQuery` means one bare JSON value per frame
(a lone SELECT/RETURNING *, or VALUE/RAW), even for an empty result.
`Documents` holds owned `JsonElement` values in that case; positional queries leave it empty.
Bare-value rows contain the same owned JsonElement as Documents, including scalar and constructed values;
the row also owns the original frame bytes for GetBytes.
Projected rows expose JSON numbers as `long` when the header column type is Int64, otherwise `decimal` (#1137), strings, booleans, null, and nested object/array values as
owned `JsonElement`. Mixed Int64/Decimal columns promote to Decimal in the engine; numeric cells
in heterogeneous columns use decimal as well, preserving embedded/client value equality.
Projected Document-frame objects omit MISSING members and retain explicit null members
(for example, `"x":null`). The header supplies each column's ordinal even when its member is omitted.
`DocumentRow` is a sealed DatabaseRow leaf with SupportsMissing true: IsMissing distinguishes
omission from explicit NULL, IsNull is false for MISSING, and GetValue/indexers return null
for either. An internal undefined JsonElement marks absence without crossing an assembly
boundary as a sentinel type. Bare-value rows retain their original JSON and are never MISSING.
The engine requires unique projection names; duplicate header names and unknown or duplicate
object members are malformed responses. This follows the authorized concrete-first row capability.
All ordinal methods now enter DatabaseRow's non-virtual bounds guard before protected typed
cores (#1264), including raw GetBytes shortcuts. Value accessors and the ordinal indexer
now throw ArgumentOutOfRangeException from the base instead of IndexOutOfRangeException.
IsMissing retains its existing ArgumentOutOfRangeException for an invalid ordinal; an empty
row's raw GetBytes shortcut now also reaches the bounds guard.
Valid ordinals retain existing invariant conversions, JSON NULL/MISSING distinctions, original
bare bytes and InvalidOperationException for absent required values or non-JSON/string byte access.

CRUD uses `DocumentId`, `DocumentVersion` and `Document` from the model assembly. Get returns
null when absent; Put returns the new stored version; Delete returns whether it removed a document.
Expected-version failures retain engine semantics. Collection operations return names, because
a server-side `DocumentCollection` is bound to an engine session and cannot cross the wire.
Catalog queries read `COHESION_SCHEMA.INDEXES`, `COHESION_SCHEMA.OBJECT_OWNERSHIP`,
`COHESION_SCHEMA.COLLECTIONS` and `COHESION_SCHEMA.FIELDS` through the ordinary query exchange.

Composite and UNIQUE index DDL and IF modifiers use Execute without new frames. Duplicate Put
and CREATE UNIQUE INDEX over duplicates return ExecutionFailure (6), preserve CD03020 and
name index/collection without key contents; the same connection accepts the next query. Non-scalar
UNIQUE keys retain CD02021. The AOT guard exercises the composite seek, metadata and duplicate
failure over InMemory and TCP (#1135).

## RETURNING completion (#1727)

QueryAsync returns rows and AffectedCount together for INSERT, UPSERT, UPDATE and DELETE with
RETURNING; ExecuteAsync drains the same result and returns its affected count. Named projections
and RAW/VALUE reuse the existing result header, Document frames, owned JSON and missing/null
accessors. Empty results retain column metadata and bare-value shape. DELETE uses pre-images;
the other writes use stored post-images and fresh metadata. Complete keeps its two Int64 fields.

DocumentExchange.ValidateCompletion now accepts an Execute result header with affected count -1
or a nonnegative value equal to the received row count. Mismatched result/affected counts and
negative affected counts below -1 still discard the connection. Owner decision 8 (2026-10-25)
requires no capability or negotiation; older clients that insist on -1 reject these responses.
This deliberately changes validation semantics without a byte-layout or version change.
That rejection is a client-side ProtocolViolation and closes the connection after the server
has already committed an autocommit statement. Its writes remain committed even though the
client reports failure; retrying a non-idempotent write can apply it again (for example,
`SET n = n + 10` changes 1 to 11, then a retry changes 11 to 21). In an explicit transaction,
the disconnect rolls back the uncommitted writes instead. Use an updated client for RETURNING;
a legacy client's rejection does not certify that an autocommit write was rolled back.

The engine materializes RETURNING inside the statement transaction and charges retained rows to
its StatementMemoryBudget (64 MiB by default). Projection, serialization preflight or budget failure rolls back all writes,
returns a terminal Failure before any header/row, and preserves the connection. Existing explicit
transaction failures remain faulted until rollback. DocumentReturningWireTests checks all forms,
metadata, ownership, raw completion bytes, failure ordering, CD05018 and transaction/session reuse
over InMemory and TCP. The AOT guard exercises the same completion contract on both transports.
Permanent wire probes also cover UPDATE/DELETE of a document written earlier in the same
explicit transaction, and the pre-RETURNING completion predicate on both transports, including
autocommit retry and explicit disconnect cleanup. The malformed-peer zero-affected case has
a valid decoded Complete and a matching result count, so it reaches ValidateCompletion's
affected-count predicate directly.

## GROUP AS and group aliases (#1729, OQ-G2)

GROUP BY term aliases and GROUP AS use existing JSON result cells and headers. Each group-array
member wraps the FROM value, UNNEST values and explicit group-term aliases; MISSING members
are absent and NULL members remain. ARRAY/FIRST, quantified predicates, HAVING and ORDER BY
execute on the server with their existing lexical scopes. Empty grouped results retain Json
metadata for the group array. EXPLAIN describes aliases without execution. InMemory/TCP tests
and the NativeAOT sample cover wrappers, scopes, owned results and empty metadata. CD00012,
CD01030/CD01031 and wrapper-budget CD05018 use the existing structured Failure response and
preserve the wire session. DML pending-buffer CD05018 (#1755) also retains unchanged documents
and connection reuse on both transports. No production client API or frame change is needed.

## Failures and pooling

### Text transactions and pool return (#1725)

BEGIN/START, COMMIT and ROLLBACK use ordinary Execute on the connection-owned session.
Snapshot is the default and READ COMMITTED is explicit. Command CRUD and collection operations
share that transaction. OQL DDL retains CD04105; failed work retains CD04101 until ROLLBACK,
or a failed COMMIT that ends it without committing. CD07002 refuses every text control when
transaction-status was not negotiated, before touching any transaction; ordinary autocommit
work remains available. Capability-free pooled-driver regressions verify refusal and clean reuse
over InMemory and TCP, including after a statement failure.

Documents advertises transaction-status. Every Execute and Command terminal response is followed
by negotiated Ready (Idle, Active or Failed), including decoded Failure. The shared client observes
both request identifiers, drains status before completing the operation, and rolls back active or
failed transactions before pooling. Reset validates Execute 64 / Complete 66 with two zero counts
and Idle status. Missing, malformed, unnegotiated or failed reset evidence discards the session.
A 2.0 or unnegotiated 2.1 peer remains usable for its rental but cannot be pooled.

Status bookkeeping after Complete uses the shared bounded cleanup token, so caller cancellation
cannot turn acknowledged COMMIT into caller cancellation. Any exception from COMMIT leaves its
outcome unknown to the caller and discards the connection, including when Complete acknowledged
the commit but its Ready status postamble was lost. A missing Ready times out with
OperationCanceledException from the five-second internal bound, independent of the caller's token;
a closed connection before Ready reports DocumentClientException (ProtocolViolation).
Disconnect cleanup never retries COMMIT. Abandoning an unfinished exchange discards the connection.
Postamble failures retain the shared protocol, transport or cleanup exception and discard the
session; they never retry an acknowledged statement or claim that committed work was rolled back.
InMemory and TCP tests cover visibility, isolation, failed commands, pooled rollback, disconnect,
cancellation/disposal races, invalid status/reset and cancellation after COMMIT acknowledgement.
Frame relays on both transports drop Complete before the client receives it, or close/withhold
Ready after forwarding Complete. They assert caller failure, a fresh physical connection on the
next rental, exactly one COMMIT on the wire, and atomic visibility from an independent session.
The NativeAOT sample exercises wire controls and reset on both transports.

### Terminal response ownership

The typed connection captures its immutable database name when it receives the shared lease
(#1313). Operation diagnostics can finish after disposal returns that lease, whose members then
refuse access. The cached name keeps diagnostics independent of the returned rental.

A statement or serialization failure ends the response with one terminal model `Failure` (72),
including after partial rows or documents, with no `Complete` after it. The client discards all
accumulated results and throws the typed error; the authenticated session remains reusable. Failure
carries the shared classification
and the server's structured `Diagnostic` values, including codes and nullable locations. Parser
diagnostics, planning and evaluation diagnostics (`CD05001`–`CD02018`), and offline `CD06102`
survive intact. The server reads the database exception carrier and composes `CODE: message`
once; the client preserves that text without adding a prefix. Located diagnostics retain their
spans; direct collection APIs retain unlocated diagnostics. An engine failure without structured diagnostics
has an empty list; the client never extracts codes from message text. The server bounds failure
text to 4096 UTF-16 characters and diagnostics to 256 (codes to 256 characters), with explicit
truncation/omission markers. Codes and locations of retained diagnostics are unchanged. This
keeps even a near-frame-sized failing identifier from turning a statement error into a broken wire.

Blank OQL collection names return `CD05001` at the quoted name's span; empty quoted names
return the parser's `CD00002`. Both preserve the connection. The typed command API rejects blank
names locally with its existing argument guard. A peer sending one through Command (69) receives
an unlocated `CD05001` Failure and can continue using the same server session.
Within an explicit transaction, that semantic command failure aborts pending work and requires
an end control before further statements. Oversized Put response preflight and query response
serialization failures follow the same rule, retaining CD05016 for the original failure and
CD04101 for later statements.

Collection refusals preserve `CD01002` (missing DROP), `CD03010` (duplicate CREATE), and
`CD03011` (schema-owned DROP) through both OQL and Command exchanges. Their OQL diagnostics
carry the statement span; command diagnostics have no source location. All are ExecutionFailure
and preserve the session, including conditional schema-owned drops.

INSERT rejects numeric literals and JsonElement parameters outside the exact decimal domain
with CD02007 before normalization, including underflow and excess fractional precision.
VALUES and computed SELECT inputs preserve the collection on failure over both InMemory and
TCP; the diagnostic span and the reusable session survive the wire unchanged.

`DocumentClientException` is a sealed `System.Exception` leaf, like Graph's model exception.
It uses the inherited diagnostic carrier, so callers catching the area root see the same diagnostics.
Before #1103 it derived from `DatabaseClientException` and owned a separate diagnostic list; keeping
that shape would hide the root carrier or require widening the shared client's constructors just for
this model. The local ancestry change avoids both. Shared client failures are translated locally,
retaining their protocol code and inner exception. The model source reports statement failures;
the shared source continues to report dial, handshake and transport failures. Its ExchangeFailed
event observes shared-client exceptions, not model failures. Pool reuse depends on terminal-response
evidence for any exception type, so this change preserves session health.
Only a fully decoded model `Failure` calls `MarkResponseComplete`. Shared `Error` is fatal;
bad order, widths, counts, enum values, trailing bytes and malformed JSON discard the session.
EOF, transport failure or cancellation during an unfinished exchange also discard it.

The rental's disposal guard prevents a second Dispose or a stale wrapper from returning a later
rental of the same underlying connection. Abort discards instead of returning it. Client disposal
drains idle pooled connections. Operation registration and Dispose/Abort share a wrapper lock: after
QueryStart, the wrapper rechecks disposal while registering the exchange with the shared core.
Disposal either prevents registration or cancels and joins the registered exchange before returning
the rental. Repeated disposal joins the same teardown task and never touches a subsequent rental.

## Diagnostics

`Assimalign.Cohesion.Database.Documents.Client` is the single internal EventSource. Shared
`Assimalign.Cohesion.Database.Client` reports dialing, pooling and connection events. Every enabled
start has one stop; no statement text, JSON content, parameter values or failure messages are logged.

| Id | Event | Level | Payload |
| --- | --- | --- | --- |
| 1 | `QueryStart` | Verbose, `Queries` | database, operation |
| 2 | `QueryStop` | Verbose, `Queries` | database, operation, status, rowCount, durationMilliseconds |
| 3 | `QueryFailed` | Error | database, operation, code, exceptionType, durationMilliseconds, suppressedCount |

Database names are bounded to 256 characters inside the enabled guard.
Operation names identify Query, Execute, Get, Put, Delete, CreateCollection, GetCollection,
DropCollection and ListCollections. Result counts include returned documents and collection names.
Status is Success, Error or Cancelled. Repeatable errors are throttled once per second per event
ID; the next emitted event includes the number suppressed. Start/stop pairs remain unthrottled.
This source has no counters; the server has lifecycle counters documented in the model design.

## AOT, packaging and extension

Serialization uses explicit JSON readers/writers and codecs, with no reflection-based object
serialization, dynamic activation or runtime code generation. The NativeAOT sample is nonpackable
and uses project-local `PublishAot=true`. Publish with `-c Release -r win-arm64` locally (Visual
Studio Installer on PATH), or `linux-x64` in the shared Database NativeAOT CI job. Both publish
analysis and execution of the published binary are gates; IL2xxx/IL3xxx warnings fail CI.
The sample executes every scalar category and verifies code-point LENGTH and Int64 COUNT over
both InMemory and TCP (#1137), alongside the existing advertised-clause checks.

Documents.Client is inventoried and built in the Database workflow, but remains NuGet-only like
Graph.Client. Model-specific Documents security remains deferred within the engine. Remote database administration,
replication and model-specific security policies are outside this wire slice. OQL INSERT, UPSERT, UPDATE and DELETE
return their affected counts through the existing completion field. Wire negotiation remains
the shared protocol's responsibility, with no model-specific version exchange. The startup version
is 2.1, retaining the major-2 projection contract; old-major peers receive the existing coded
startup refusal and close before authentication. See [Shared startup 2.1](#shared-startup-21-1105)
for #1105's capability negotiation.

## Graph precedent differences

- JSON preserves whole documents and nested values; projected rows use a header plus Document (65)
  objects. MISSING omits a member; explicit NULL emits `"x":null`. Graph's typed scalar/path
  encodings do not represent this contract.
- Commands add CRUD, expected versions and collection names alongside OQL INSERT.
- A dedicated terminal Failure carries diagnostics and gives the pool explicit reuse evidence.
  Bounded failure text/cardinality keeps error responses below the frame limit.
- The typed exception uses the root diagnostic carrier and owns its protocol code, like Graph;
  terminal-response evidence remains independent of exception ancestry.
- A rental disposal guard closes the stale-wrapper return hazard locally.
- Server recovery event IDs 1–2 remain stable; lifecycle events occupy 3–11 and parse failure 12.
  Repeatable Warning/Error events are throttled with suppression counts under rule 13.
- The server validates timer bounds at creation and tracks rejection cleanup through shutdown,
  preventing malformed options or an unobserved over-limit peer from escaping lifecycle ownership.

The [protocol layout](../../Assimalign.Cohesion.Database.Documents/docs/DESIGN.md#document-wire-family)
is authoritative for bytes and completion semantics. Tests drive both transports, all advertised
OQL clauses and commands, malformed responses, lifecycle limits, failure recovery and telemetry.
`DocumentClientDiagnosticTests` compares embedded and wire carriers over InMemory and TCP for
parse, plan, division-by-zero, missing-parameter and read-only system-collection rejections,
including multiple parser diagnostics and direct collection writes. It verifies complete diagnostic
fields, composed text, a successful next command and reuse of the same pooled server session.

JSON result and parameter writers use `JsonElement.WriteTo` so the configured writer depth
of 256 applies, including values deeper than 64 levels. The other wire readers explicitly set
256. Embedded stored-document validation and query reads explicitly use 128; system-collection
JSON uses fixed, one-level objects and cannot carry arbitrary nested content.

## Shared startup 2.1 (#1105)

The shared client reads the negotiated Ready version and capability intersection. Documents agrees 2.1 with transaction-status and retains its existing structured Failure payload; it does not adopt the core Diagnostics frame. A negotiated 2.0 peer still sends empty Ready.

## Dedicated test actors (#1285)

Deadline-dependent peers and busy test drivers use the linked Storage test helper's LongRunning threads. Ordinary async driver continuations stay on their actor scheduler, without changing SynchronizationContext. Existing deadlines of 25 seconds or more are hang guards. Runner settings impose no parallel-thread cap. See the [scheduling audit](../../Assimalign.Cohesion.Database.Storage/docs/TEST-HYGIENE-AUDIT.md) for every original Task.Run site, the exact journal counters and the physical index-work guards.

Reference consulted: RavenDB test/StressTests/Voron/InvalidReleasesOfScratchPages.cs:39–68 and :71–103 use LongRunning stress drivers. No code was copied.

## Document access estimates (#1527)

EXPLAIN remains a nonexecuting query returning one JSON document per plan row. IndexSeek now
includes an Int64 index-entry estimate and labels complete counts or lower bounds in Detail.
IndexIntersection has IndexSeek children and a minimum-input upper bound, before JSON reads;
actual_rows remains JSON null. The existing nullable count members and Document frames carry
these values over InMemory and TCP, without a protocol-version or client API change. The AOT
consumer checks intersection results, both input descriptions and nonexecuting behavior.

## Documents diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Debugger inspection (#1470)

Client debugger views expose the captured database name, stored result metadata and counts from arrays materialized by the result/row constructors. They omit live connection state, transport settings and row-value buffers, and never enumerate results.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Engine-registered function execution

Execute/Query send ordinary OQL text; no client-side registration or catalog argument is needed.
The server binds application scalar and aggregate names against its engine-wide frozen catalog.
Existing result headers preserve declared types, including empty results. CD05017 callback
failures use the existing Failure exchange with one message prefix and structured spans; the
connection remains reusable under the existing policy. DocumentRegisteredFunctionWireTests
covers registered scalars, aggregates and NULL/MISSING-aware calls over InMemory and loopback TCP.
No client production API, frame layout, format version or dependency changes.


The model client NativeAOT sample independently registers lower_tag, rank_total and the
compiled derived has_value function before building its real server. Each existing transport run
executes three additional checks: exact string/metadata for the typed scalar, Boolean results
and metadata for MISSING/NULL/valued inputs through the protected core, and exact Decimal
aggregate result/metadata. This client/server sample is separate from the engine recovery fixture;
both require their own publish/execution evidence. No sample project reference changes are needed.

Unknown engine-resolved function names use ExecutionFailure rather than ParseFailure, with
no StatementParseFailed event. Application callback timeout and I/O errors use the model
callback diagnostic and leave the exact wire session reusable after a completed failure.

## Projection depth recovery (#1731)

Both evaluators derive depth from the serialized row shape: lone stars and RAW/VALUE are bare;
other projections reserve one object level. Developer-function JSON follows the same check.
Depth refusals preserve located CD05015 and the exact server session on InMemory and TCP.
The row writer also translates its own depth failure with the statement span, allowing the
existing terminal Failure path to recover even if evaluation missed an overdeep value.

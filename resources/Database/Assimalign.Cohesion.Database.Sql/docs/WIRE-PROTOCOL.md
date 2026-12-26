# Sql wire family

## Ownership and compatibility

`SqlProtocol.Family` is fixed when the endpoint accepts a connection. The model
owns `SqlProtocolMessageType`, ProtocolExecuteMessage, ProtocolResultHeaderMessage,
and ProtocolResultCompleteMessage. The frame, startup, error, and lifecycle formats
come from [Database.Protocol](../../Assimalign.Cohesion.Database.Protocol/docs/DESIGN.md).
All five models use protocol 3.0. Startup and handshake Ready each carry a mandatory
counted capability list. The built-in families agree an empty list. An incompatible
version receives UnsupportedVersion before authentication. The model’s Client package owns
parameter encoding and result materialization; the shared Client only runs exchanges.

Use `SqlProtocolMessageType` for model messages and cast to
`ProtocolMessageType` at the frame boundary. The channel keeps the same
message family for its lifetime.

## Exchange

After the shared Startup/Authenticate/AuthenticateResponse/Ready handshake, execute
one statement at a time. Result-bearing statements return a header, zero or more
rows, and completion. Other statements return completion without rows.
A statement failure sends Error in place of completion. Ready follows completion,
ParseFailure or ExecutionFailure and carries transaction status and retained state.
Malformed payloads, unknown messages and bad ordering close the session.
The decoded parameter values of one statement may take as much memory as `StatementMemoryBudget`
(64 MiB by default). An array counts with the copy of its cells that the statement makes. More gives
ExecutionFailure with `CS05067` before a value is decoded.
Writing statements encode and size-check the header and every row before their commit or
explicit-transaction statement completion. DML enumeration and disposal finish inside its undo
bracket; DDL and transaction control prepare their fixed completion before execution/commit.
Result failures precede any committed write or result frame and roll back only the DML statement.
Read-only SELECT, EXPLAIN, system views and SHOW encode during delivery. A late result failure
ends even a partial exchange with ExecutionFailure; the client discards partial columns and rows.
Both paths keep the connection and explicit transaction usable on result failures.
CS05045 identifies uncoded result failures and size refusals; already-coded failures retain
their diagnostics. Size refusals correspond to SQLSTATE 54000 and report encoded bytes and
ProtocolFrameHeader.MaxPayloadLength (currently 16 MiB) for each header/row. Neither path has an
aggregate result cap. Writes retain their prepared payloads for delivery without re-encoding;
reads retain only the current encoded frame. Diagnostics, when present, immediately precede
Error. A transport failure during delivery is terminal; a committed write is never reported as
an ordinary statement failure (#1651).
ExecutionFailure carries a structured diagnostic. Division by zero uses `CS02001`,
numeric overflow uses `CS02002` and a sign over a non-numeric operand uses `CS02003`.
A parse or walk that exhausts the thread stack uses `CS05004`. The expression
nesting limit (256 levels by default, configurable within 32..4096) produces
ParseFailure with `CS00006` before execution. A chain of `AND` or `OR` terms counts
as one level.
A column reference in an `INSERT ... VALUES` row or in a `LIMIT` or `OFFSET` count,
including a subquery's count, produces ExecutionFailure with `CS01005`. A function
called with invalid arguments uses `CS01006`. Both failures arise during planning
and leave the session ready.
There is no pipelining or multiplexing. Terminate closes; Ping receives Pong while ready.

The model-owned exchange has this order.

```mermaid
sequenceDiagram
    participant Client as "Sql.Client"
    participant Server as "Sql endpoint"
    Client->>Server: Execute (64)
    opt Result set
        Server-->>Client: ResultHeader (65)
        loop Each result
            Server-->>Client: ResultRow (66)
        end
    end
    opt Diagnostics available
        Server-->>Client: Diagnostics (14)
    end
    Server-->>Client: ResultComplete (67), or Error (10)
    Server-->>Client: Ready (4) with statement status
```

## Payload layouts

All fixed integers below are big-endian. A `string` is an i32 nonnegative UTF-8 byte
length followed by that many bytes. The outer envelope is u32 payload length, u8
type, then payload; no payload exceeds 16,777,216 bytes. Counts are signed i32 and
must be nonnegative. Writers emit exactly the fields below with no padding.

| Byte | Direction | Payload |
| --- | --- | --- |
| 64 Execute | Client to server | string statement, i32 parameterCount, repeated (string name, i32 encodedLength, encoded scalar component) |
| 65 ResultHeader | Server to client | i32 columnCount, repeated (string name, u8 DatabaseType, i32 MaxLength; -1 when unbounded) |
| 66 ResultRow | Server to client | Concatenated self-describing scalar components, in column order; no count prefix |
| 67 ResultComplete | Server to client | i64 affectedCount; -1 for queries, n for writes including RETURNING |

Parameter names are unique and values contain exactly one component. Returned rows
contain one component per header column; null carries its own type tag. SQL query completion uses -1; writes report their affected count. Explicit BEGIN/COMMIT/ROLLBACK are statement text on Execute.

## Scalar component encoding

Each component begins with one u8 DatabaseType tag. Its payload follows immediately.
Fixed-width values have no length prefix. `signed(N)` below means the two's-complement
N-bit integer with its sign bit XORed, emitted most-significant byte first; reverse
that sign-bit XOR to decode. `escaped` replaces each 00 byte with 00 FF and appends
00 00. Strings on this wire use binary collation id 0 and exact UTF-8 bytes.

| Tag | Type | Payload after tag |
| --- | --- | --- |
| 0 | Null | Empty |
| 1 | Boolean | u8 0=false, 1=true |
| 2 | Int8 | signed(8) |
| 3 | Int16 | signed(16) |
| 4 | Int32 | signed(32) |
| 5 | Int64 | signed(64) |
| 6 | Float32 | Folded IEEE-754 32-bit bits, big-endian |
| 7 | Float64 | Folded IEEE-754 64-bit bits, big-endian |
| 8 | Decimal | Sign byte; normalized exponent and decimal digits as described below |
| 9 | String | u8 collation=0, escaped UTF-8 |
| 10 | Binary | escaped bytes |
| 11 | Date | signed(32) day number since 0001-01-01 (day zero) |
| 12 | Time | signed(64) ticks since midnight (100 ns/tick) |
| 13 | DateTime | signed(64) ticks since 0001-01-01, then u8 kind (0 unspecified, 1 UTC, 2 local) |
| 14 | DateTimeOffset | signed(64) UTC ticks since 0001-01-01, then signed(16) offset minutes |
| 15 | TimeSpan | signed(64) duration ticks |
| 16 | Guid | 16 RFC 4122 big-endian bytes |

Tags 17 and 18 are JSON identities in DatabaseType, but are not scalar components
supported by this family. Nested documents use their own family. Unknown tags reject.

For floats, canonicalize NaN to positive quiet NaN (7FC00000 / 7FF8000000000000),
then complement all bits for a negative IEEE bit pattern or set the high bit for a
nonnegative pattern. Decode by clearing a set high bit, otherwise complementing.
This preserves negative zero and infinities.

Decimal zero is the single sign byte 1. Nonzero values use sign 0 (negative) or 2
(positive), followed by u8 (base-10 exponent + 64), normalized significant digits
(each digit encoded as digit+1), and terminator 00. Remove leading/trailing zero
digits; the value is d1.d2... times 10^exponent. For negatives, complement every
byte after the sign, including the terminator (FF). This is System.Decimal's
96-bit coefficient / scale 0–28 value domain, not an IEEE floating-point decimal.

Golden payload examples (hex): Execute("X", no parameters) =
`00 00 00 01 58 00 00 00 00`; one header column ("id", Int64) =
`00 00 00 01 00 00 00 02 69 64 05 FF FF FF FF`; completion(42) =
`00 00 00 00 00 00 00 2A`. The existing server tests exercise these model payloads;
ProtocolMessageTests additionally fixes these payload bytes.

## Statement diagnostics

If a statement has warnings or errors, SQL sends one bounded Diagnostics frame
immediately before Error, ResultComplete or CopyComplete. Error carries the protocol
category and plain detail. The client preserves codes, severity, messages and source
locations in the diagnostic collection.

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

A write with RETURNING emits ResultHeader and ResultRow frames followed by
ResultComplete with its affected count n. Ordinary SELECT reports -1. Projection
failures roll back the statement before any result frame is sent.

## Offline diagnostic carriers (#1350)

Offline refusals and unconfirmed commits carry their model codes in Diagnostics. The detail stays separate from the code.


## Record decode context (#1372)

Confirmed record decoding errors keep the existing execution-failure frame and corruption code.
Their message identifies the page and slot; the in-process nullable SlotIndex is not a new wire
field. The server sends diagnostic codes separately from the detail.

## SELECT-only execution analysis (#1522)

EXPLAIN ANALYZE is ordinary Execute SQL text over SELECT query bodies. Plain EXPLAIN never
executes its data statement. Both return the existing eight-column plan result, with optional
Int64 estimated_rows/actual_rows values in the already nullable count columns. Detail identifies
exact probes, incomplete lower bounds and heuristic join estimates; actual counts describe
candidate work before residuals. A parent's count excludes correlated descendants; repeated child
invocations accumulate on the child's nodes. No new message type, frame shape or startup version is added.
Data-changing analysis normally fails CS05057 (0A000); the earlier read-only catalog check
retains CS04021 for system-relation mutations. Hash-build grant exhaustion fails CS05067
(53200) through the ordinary diagnostic carrier; the resx message contains no repeated code prefix.
No standalone ANALYZE maintenance, persisted statistic or hash spill is introduced.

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

### Kernel code convention (#1470)

Shared-kernel diagnostic identities use the `CK` prefix and five decimal digits; their stable
allocations are in the [Database registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md).
This changes string identities only. Diagnostic severity, SQLSTATE meanings, numeric wire error
kinds, protocol version and frame layouts retain their existing definitions.

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

# Assimalign.Cohesion.Database.Sql.Protocol design

## Spatial cells

Execute parameters and result rows carry the shared self-delimiting
EWKB component with tag 22 for geometry or 23 for geography. ResultHeader
uses the same byte and no extra element field. NULL uses the ordinary null
component. The receiving client checks the family against the header.

## Array cells in Execute and results

ResultHeader begins with a big-endian Int32 column count. Each entry has a name,
one type byte and an Int32 maximum length (`-1` when absent). Only type 21 appends
an element byte from 1 through 19. The length describes that element.

An Execute parameter contains one complete DatabaseValueCodec cell. The
same encoding forms a result row component. Array tag `15` (hex) precedes a
one-byte element type, a four-byte big-endian count (0 through 65,535), a
low-bit-first bitmap (1 for NULL) and ordinary tagless payloads for each
present element. The map occupies one byte per eight positions, rounded
up. A null array uses the NULL tag. Invalid element types, excessive counts,
short maps, short runs and excess data at the parameter or row boundary
produce protocol violations. The reader verifies the run before allocating
its result.

This independently consumable contract library owns Sql framing payloads, validation and transferred values. It references only shared Database.Protocol. The engine and client use the same CLR DTO types and family singleton; there are no duplicate DTOs or type forwarders. Model request, planner, executor, catalog, storage and server state remain engine-owned.

The arrows show references:

```mermaid
flowchart LR
    Engine["Database.Sql"] --> Wire["Database.Sql.Protocol"]
    Client["Database.Sql.Client"] --> Wire
    Wire --> Shared["Database.Protocol"]
```

Span-based codecs and explicit value handling keep the library compatible with trimming
and NativeAOT. This assembly defines the ProtocolMessageFamily once. Its tests check the
encoded bytes and rejection of malformed payloads. The engine and client own the integration
tests for the exchange.

## SQL outbound window

CopyTo (68) carries the Execute payload with zero parameters. CopyStart (69)
sets the frame window for CopyData (70). CopyComplete (71) closes the export
and CopyAcknowledged (72) returns credit. COPY through Execute receives CS05096.

The offsets below include the shared five-byte header. All numbers are big-endian. The
hexadecimal bytes show an eight-frame window and its first acknowledgment.

| Frame | Byte offsets | Field | Example bytes |
|---|---|---|---|
| CopyStart, server to client | 0–3 | UInt32 payload length, 4 | `00 00 00 04` |
| | 4 | Type 69 | `45` |
| | 5–8 | Positive Int32 window size W in frames | `00 00 00 08` |
| CopyAcknowledged, client to server | 0–3 | UInt32 payload length, 8 | `00 00 00 08` |
| | 4 | Type 72 | `48` |
| | 5–12 | Nonnegative Int64 cumulative count of fully delivered CopyData frames for this COPY | `00 00 00 00 00 00 00 08` |

CopyData carries 1–16,384 uninterpreted UTF-8 export bytes. The client acknowledges every W
completed destination writes and omits the final partial window. The server needs credit only
before sending another CopyData at a full window. With W = 8, at most 131,072 unacknowledged
payload bytes can be in flight. Thirty seconds waiting at a full window without progress
ends the session with CS07001. Repeating the current count grants no credit and leaves the
deadline in place.

CopyComplete never waits for acknowledgment. When an export ends and the session stays open,
if the number of CopyData frames sent is a positive multiple of W and exceeds the acknowledged
count, the server accepts one acknowledgment for that exact total as the next inbound frame.
This lets an acknowledgment already in transit cross CopyComplete or the Error for a failed
export. Any intervening request closes the allowance. An invalid acknowledgment payload, a count
that decreases or exceeds frames sent, or any other acknowledgment outside COPY ends the session
with CS07002.

CopyComplete is exactly two big-endian Int64
nonnegative counters: data rows (excluding header), then total CopyData bytes. Each row needs
at least its LF, so rows cannot exceed bytes. CK07005 refuses
invalid parameters, malformed payloads, unexpected response order, invalid chunk lengths,
truncated streams and malformed or mismatched counters.
Structured Diagnostics may immediately precede a terminal Error or completion. An incomplete or
malformed response never certifies a reusable connection. On a statement Error before CopyStart,
the snapshot is already released and the client throws while preserving the transaction. The SQL
client discards its connection on a statement Error after CopyStart. Ready follows completion or statement Error.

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

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Message identifiers

`SqlProtocolMessageType` defines the SQL message identifiers. The shared frame
reader and writer use `ProtocolMessageType` for the same byte values.

## Debugger inspection

Concrete source types with explicit nonpublic instance state use a private nested DebugView
and debugger display/proxy attributes. The view is the last member in the same type file and
exposes only reviewed public/protected state through read-only properties. Exception and
EventSource types remain excluded. A type with no state to filter keeps its normal member view;
a type whose base supplies both debugger attributes inherits that view.

Inspection does not perform I/O, take lifecycle locks, mutate state, invoke application callbacks,
or materialize lazy results. The additions are debugger metadata and nested helper types; existing
instance fields, runtime operations, error identities, data formats and protocol contracts do
not change. SDK and Studio source are outside this rule's scope.

Protocol data carriers whose only storage is public/protected data or compiler-generated
auto-property backing keep the normal debugger member view. No new protocol projection or wire
member is introduced.

## Retained session reset (#1717)

The last statement Ready certifies both transaction state and retained session state. SQL reports
currval/lastval entries or timeout settings different from the session reset values; Graph and
Documents always report zero retained state. ProtocolMessageFamily declares ResetStatement
(SQL: DISCARD ALL; Graph/Documents: null). Pool return sends ROLLBACK only when needed, then
rechecks the new Ready before sending the declared reset only for retained state. Reuse requires
Idle plus zero retained state. A clean idle return performs no exchange. A failed, malformed or
timed-out reset discards the connector. The strict two-byte payload is covered by codec and scripted/live transport counters.

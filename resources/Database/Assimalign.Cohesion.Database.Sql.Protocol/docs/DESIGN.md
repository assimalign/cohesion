# Assimalign.Cohesion.Database.Sql.Protocol design

## Array cells in Execute and results

Result header format 2 retains its `-2` marker and column count. Each entry
has a name, one type byte and a nullable Int32 maximum length (`-1` when
absent). Only type 21 appends an element byte, from 1 through 19. The
length describes that element. Scalar-only headers retain their exact
bytes. Protocol negotiation, capabilities and message types are unchanged.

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

The SQL family gates CopyTo (80), CopyStart (81), CopyData (82), CopyComplete (83) and
CopyAcknowledged (84) on `sql.outbound-window`, independent of bulk. Protocol 2.1 negotiates
the exact capability name in Startup and Ready. A peer offering only the retired name or no
export capability can still execute ordinary SQL. The client refuses COPY locally with
CS05096. The server returns the same code for COPY through Execute or an unnegotiated
CopyTo request, before sending any export frame. CopyTo carries the Execute payload with
zero parameters.

The offsets below include the shared five-byte header. All numbers are big-endian. The
hexadecimal bytes show an eight-frame window and its first acknowledgment.

| Frame | Byte offsets | Field | Example bytes |
|---|---|---|---|
| CopyStart, server to client | 0–3 | UInt32 payload length, 4 | `00 00 00 04` |
| | 4 | Type 81 | `51` |
| | 5–8 | Positive Int32 window size W in frames | `00 00 00 08` |
| CopyAcknowledged, client to server | 0–3 | UInt32 payload length, 8 | `00 00 00 08` |
| | 4 | Type 84 | `54` |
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
client discards its connection on a statement Error after CopyStart. If transaction-status was
negotiated, existing Ready follows completion/Error, as with Execute.
The SQL exchange requests this status explicitly through DatabaseProtocolExchange's constructor;
it does not extend the shared client's 5/64/69 automatic recognition. No shared protocol/client
edits or version bump are needed. The exchange changes neither transaction nor retained state.

## Execute transaction status (#1540, D5)

SQL and Graph advertise the shared `transaction-status` capability in protocol 2.1. Startup Ready
keeps its version/capability payload. When negotiated, each Execute (also Graph ExecutePaths)
ends with an existing Ready frame (byte 4) after ResultComplete/PathsComplete or a statement Error.
Its payload is exactly two bytes: ASCII `I` idle, `T` explicit transaction active or `E` explicit
transaction failed, then a retained-session-state byte (`0` clean, `1` requires reset). Other
lengths and retained-state bytes are malformed (CK07002). This replaces the former one-byte
payload and public record without a compatibility reader (#1717). The existing transaction-status
capability gates it; no new identifier, protocol version or on-disk format is introduced.
Unnegotiated peers retain their original bytes. Ping/Pong and terminal connection errors have no
postamble. Malformed status payloads use CK07002 and are protocol violations.

The capability also defines parameterless reset: Execute byte 5 carries the usual length-prefixed
UTF-8 `ROLLBACK` followed by a zero Int32 parameter count. Success is ResultComplete byte 8 with
an Int64 affected count of zero, then Ready `I`. An error or any other completion/status discards
the connector. Clients never determine transaction state by recognizing user command text.

PostgreSQL reports the same idle/active/failed distinction after a command cycle in
`src/backend/tcop/dest.c:268-281` and `src/backend/access/transam/xact.c:5058-5090` (local PostgreSQL
clone). This copies the state contract only; no source code is copied.

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Rules audit after main cleanup

The model protocol extension container is partial. Its public Family and message extensions,
identifiers, capabilities and encoded payloads are unchanged.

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
timed-out reset discards the connector. Startup Ready, Ping/Pong and unnegotiated framing stay
unchanged. The strict two-byte payload is covered by codec and scripted/live transport counters.

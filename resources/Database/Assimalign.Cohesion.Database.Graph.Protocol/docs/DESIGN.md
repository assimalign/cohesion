# Assimalign.Cohesion.Database.Graph.Protocol design

The Graph encoder writes `IList` values, including typed CLR arrays, with
list tag 1. Values assignable to `byte[]` use the binary scalar encoding.

## Vector and point encoding

Value tags 8 and 9 and path property tags 15 and 16 belong to the single Graph
wire format on both InMemory and TCP. Peers do not negotiate these tags.

| Value | Parameter or GraphValueCodec tag | Path property tag | Bytes after tag |
| --- | --- | --- | --- |
| `DatabaseVector` | 8 | 15 | Little-endian Int32 byte count and one shared vector component (9–64,005 bytes) |
| `GraphPoint` | 9 | 16 | Little-endian Int32 SRID, dimension byte 2 or 3, then little-endian Float64 X, Y and optional Z |

The shared component encodes 1–16,000 finite Float32 coordinates. Supported SRIDs
are 0 (2D or 3D), 4326 and 7203 (2D), 4979 and 9157 (3D). A result column uses
bit 7 and row tag 1 followed by a little-endian Int32 length and the tagged value.
Declared types use `DatabaseType.Vector` and `DatabaseType.Geometry` respectively.
The same values can occur in a list or map. A malformed component or an invalid
result header is a protocol violation. SQL arrays, vectors and general spatial
values in a scalar envelope fail parameter admission with `CG03003`.

This independently consumable contract library owns Graph framing payloads, validation and transferred values. Its direct contract references are Database.Protocol and Database.Types for scalar and diagnostic values. The engine and client use the same CLR DTO types and family singleton; there are no duplicate DTOs or type forwarders. Model request, planner, executor, catalog, storage and server state remain engine-owned.

The arrows show references:

```mermaid
flowchart LR
    Engine["Database.Graph"] --> Wire["Database.Graph.Protocol"]
    Client["Database.Graph.Client"] --> Wire
    Wire --> Shared["Database.Protocol / Types"]
```

Wire bytes, limits, malformed-payload behavior and exception text are preserved. Span-based codecs and explicit value handling remain trimming and NativeAOT compatible; no reflection serializer or dynamic discovery is introduced. The ProtocolMessageFamily is defined exactly once in this assembly. Existing codec tests live in this project's tests; engine/server/client integration tests retain their existing owners.

GraphProtocolPathMessage measures a path with GetEncodedLength and encodes directly into a
caller-owned Span<byte>. The same bounded traversal measures and writes scalar tags, integer
bits, decimal parts and UTF-8 bytes, without List<byte>, temporary primitive arrays or a final
ToArray copy. Encode() remains an owned-array convenience. Measurement refuses a path above
the per-frame 16 MiB bound before payload allocation. GraphPathEncodingTests compare the bytes
with the original primitive codec for every property tag, Unicode and reverse traversal.
Path payloads still repeat entities; no entity deduplication, capability or version change is
introduced (#1539 owner default).
GraphValueCodec is the sole public facade. The stateless internal GraphValueEncoding algorithm is compiled through explicit CohesionSharedSource items in Graph and Graph.Protocol. Each local wrapper supplies an internal struct implementing static abstract message getters. The generic algorithm reads a getter only on a throw path, preserving the culture active at failure and local resource ownership with zero resource lookups on successful encoding, decoding or size measurement. No strings are cached. Only CompositeLimit, CompositeMalformed and CompositeRequired are shared resource text; engine-only keys stay in Graph. No family singleton, EventSource, lock or mutable static state is linked.

## Index definitions and ranked search results

The client sends CREATE POINT INDEX, CREATE FULLTEXT INDEX, CREATE VECTOR INDEX, SEARCH and DROP INDEX as ordinary GQL.
Full-text queries take strings. Vector queries accept a DatabaseVector or numeric
array parameter, including a CLR float array. SCORE AS returns a Float64 column
through the existing result encoding on InMemory and TCP. SHOW INDEXES appends
INDEX_KIND, ELEMENT_KIND, ANALYZER, DIMENSION and SIMILARITY to DATABASE_NAME, LABEL_ID, LABEL_NAME,
INDEX_NAME, PROPERTY_KEY and IS_UNIQUE. Each label or type and property pair
occupies one row. The label columns identify the type for RELATIONSHIP rows.
ANALYZER applies only to FULLTEXT. VECTOR supplies DIMENSION (Int32) and
SIMILARITY (String, cosine or euclidean). Other kinds return NULL in both columns.
POINT has NULL for ANALYZER, DIMENSION and SIMILARITY. Its extent stays in the
engine catalog. The existing GraphPoint parameter tag, Float64 distance and
Boolean box result use ordinary row framing over InMemory and TCP.

## Execution budgets (#1533)

The engine streams internal read bindings and applies deterministic retained-memory and physical-work
budgets. Unordered read LIMIT may stop expansion (D4); final results stay materialized until statement
completion. GraphQueryLimits carries optional lower MemoryBytes and WorkUnits, with positive engine
ceilings of 256 MiB and 1,000,000 units by default. It is an in-process request contract; no grammar,
Execute payload, capability, wire version or disk format changes. See the engine DESIGN for ownership,
CG05020/CG08021 and the preserved 64-hop trail limit.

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

## Graph diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Debugger inspection (#1470)

GraphProtocolPathWriter has an empty debugger view: its internal length and private Span buffer are not exposed or captured. Inspection performs no measure/write traversal and introduces no boxing of ref-like state. Static protocol codecs remain unchanged.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

## Retained session reset (#1717)

The last statement Ready certifies both transaction state and retained session state. SQL reports
currval/lastval entries or timeout settings different from the session reset values; Graph and
Documents always report zero retained state. ProtocolMessageFamily declares ResetStatement
(SQL: DISCARD ALL; Graph/Documents: null). Pool return sends ROLLBACK only when needed, then
rechecks the new Ready before sending the declared reset only for retained state. Reuse requires
Idle plus zero retained state. A clean idle return performs no exchange. A failed, malformed or
timed-out reset discards the connector. The strict two-byte payload is covered by codec and scripted/live transport counters.

# Assimalign.Cohesion.Database.Types — Design

## One-dimensional arrays

`DatabaseType.Array` has tag 21. Its `DatabaseTypeInfo.ElementType` holds a scalar
descriptor with tag 1 through 19. Null, Vector and Array are invalid element
descriptors. Every other descriptor has a null `ElementType`. Length, precision
and scale on the array describe its elements.

A value cell starts with `15` (hex), a one-byte element tag, then a four-byte
big-endian count from 0 through 65,535. The next `ceil(count / 8)` bytes store
nulls. Zero-based position `i` uses bit `i % 8` of byte `i / 8`, starting at the
least significant bit. A set bit omits that payload. Unused bits must be zero.
The remaining payloads use the existing scalar representation in order, with
the scalar tag omitted. Strings retain their binary collation byte. Character
and JSON use string payloads and JSONB uses binary payloads. The reader first
walks the null map and complete payload run before allocating a typed result.
A null array is the ordinary single-byte NULL component. The empty INTEGER
array is `15 04 00 00 00 00`.

A B-tree component begins with Binary tag `0A`. Its unescaped body has one
`01` and the full scalar identity component per present element, or one
`02` per null element. The caller supplies collation and SQL equality
normalization. The binary writer escapes each zero as `00 FF` and terminates
the body with `00 00`. Consequently a shorter prefix sorts first, including
the empty array, and a null element follows all present elements. The value
cell retains the original values for delivery.

## Character identity (#1437)

`DatabaseType.Character` is the shared catalog/result type byte **19**, distinct from String (9).
It represents fixed-length CHAR and keeps the wire honest without duplicating the string codec.
As with JSON's text representation, CHAR row payloads use the existing String tuple component;
the catalog or result header supplies the logical identity and declared length. SQL owns blank
padding and trailing-space comparison: it trims CHAR index keys before calling the shared string
writer with the resolved collation. The key writer, reader, collation set and Indexing layout do
not change. SQL's record-space gate advances to 12; there is no legacy-reader or upgrade path.

The shared scalar type system (area architecture:
[docs/resources/Database/DESIGN.md](../../../../docs/resources/Database/DESIGN.md) §3.2). One rule drives everything
here: **all type intelligence is spent at encoding time so that comparison time is a
raw unsigned byte compare.** That is the design center `Database.Indexing` documents
for `IndexKey` (the memcmp-key approach of InnoDB and FoundationDB tuples) — this
project owns the encodings; Indexing owns the physical structures that compare them.

## Numeric vector components (#1627)

`DatabaseVector.Create(ReadOnlySpan<float>)` copies 1 through 16,000 coordinates into
owned storage. The dimension is fixed for the lifetime of the value. `Components`
returns a read-only span without copying. NaN and infinity can make distances
undefined. Construction rejects them and canonicalizes negative zero to positive
zero. All other finite values, including subnormals, retain their IEEE 754 bits.
For `DatabaseTypeInfo(Vector)`, a supplied `MaxLength` is the exact dimension.
A null dimension admits any supported vector. Decimal precision and scale have
no role in vector values or their encoding.

The key and parameter encodings start with the tag byte `14` (hex), followed by
one four-byte big-endian word per coordinate and the four-byte terminator
`00 00 00 00`. The coordinate word is the binary32 bit pattern with the sign bit
flipped for nonnegative values and every bit complemented for negative values.
Finite words run from `00800000` through `FF7FFFFF`. The reader also excludes
`7FFFFFFF`, the noncanonical encoding of negative zero. It inspects words only
at coordinate boundaries, so zero bytes inside a coordinate cannot end a vector.
The component occupies exactly `4 × dimension + 5` bytes, at most 64,005 bytes.

Vectors compare lexicographically by numeric coordinate, including across dimensions.
The first differing coordinate decides the order. A proper prefix sorts first because
its terminator is smaller than every coordinate word. Equal vectors have the same
dimension, coordinates, encoding and hash code. The hash serves in-process collections.
Cross-type comparison uses the tag. For example, `[-1, 0, 1]` encodes as
`14 407FFFFF 80000000 BF800000 00000000`.

`ReadVector` and `Skip` validate coordinates and bounds through the terminator.
Only the typed read materializes the vector. A dimension outside the supported
range raises `DatabaseTypeException` (CK02003). A nonfinite coordinate or an
encoded negative zero raises the same exception (CK02004). Truncation follows the
ordinary key error path. A reader built before tag 20 raises `DatabaseTypeException`
when reading or skipping the new component in a key or decoding a statement
parameter. The component encoding is independent of page storage.

## Shared diagnostics (#1577)

`Diagnostic`, `DiagnosticSeverity` and `DiagnosticLocation` moved here from Language on
2026-10-16, unchanged. Both language parsers and model-neutral execution results use these
values; Types has no dependency on a parser or execution package.

## Design intent

Five model engines store and index values. If each defined its own ordering, a key
written by the SQL engine and read by an index cursor — or replicated to another
node — could disagree about order, which corrupts range scans silently. Centralizing
identity (`DatabaseType`), collation, and encoding in one leaf project every model
references makes cross-model ordering a compile-time fact rather than a convention.

## Why-this-not-that decisions

- **Self-describing components (a `DatabaseType` tag byte per component)** rather
  than schema-required decoding. Costs one byte per component; buys: nulls with
  defined order (tag 0 sorts first), deterministic cross-type ordering (by tag),
  decodability without a schema in hand (debugging, generic tooling, replication),
  and loud failures on type mismatch. Schema-directed tagless encoding is a
  measured-need optimization that can arrive later behind the same writer surface.
- **Sealed `Collation` set instead of pluggable collations.**
  A collation is a *persistence contract* — its id is inside every encoded key on
  disk. Runtime-registered collations would make file portability depend on process
  configuration. Adding one is deliberately a kernel change here. `Binary` compares
  by Unicode code point (equals UTF-8 byte order), *not* `string.CompareOrdinal` —
  UTF-16 code-unit order disagrees with code-point order for supplementary-plane
  characters, and the byte encoding is the ground truth.
- **Three deterministic index-backed collations (#1025).** `Binary` (id 0) keeps
  UTF-8 unchanged; `CaseInsensitive` (id 2) applies Unicode default simple case
  folding; `CaseAccentInsensitive` (id 3) applies canonical decomposition, removes
  all `Mn`/`Mc`/`Me` marks, then applies the same fold. Canonical decomposition
  includes Hangul and excludes compatibility decomposition. Simple folding uses
  the `C` and `S` mappings, excludes Turkic tailoring, and does not expand sharp S
  into `ss`. Combining marks remain significant under `CaseInsensitive`.
- **Unicode 17.0 data is pinned in source.** Neither the three byte transforms nor
  their comparisons and hashes use runtime normalization, casing, or `CompareInfo`.
  They work identically under invariant globalization and across ICU upgrades.
  [The generator](../../../../scripts/resources/Database/Generate-CollationUnicodeData.ps1) verifies SHA-256 hashes
  of the official [CaseFolding.txt](https://www.unicode.org/Public/17.0.0/ucd/CaseFolding.txt)
  and [UnicodeData.txt](https://www.unicode.org/Public/17.0.0/ucd/UnicodeData.txt) inputs;
  [Unicode License v3](UNICODE_LICENSE.txt) covers the generated tables. Updating
  Unicode behavior requires a new persisted collation identity, never replacing
  the mappings of an existing id.
- **Folded keys contain only canonical bytes.** Layout is the existing type tag,
  stable collation id, and escaped/terminated transformed UTF-8. There is no original
  spelling tie-breaker: equal strings must have identical keys and unique-lock
  hashes. The reader returns the canonical comparison value for folding collations;
  row/value storage retains original spelling. Binary keys keep their prior bytes.
- **Legacy `Invariant` (id 1) is not index-backed.** It retains linguistic scan
  comparison and matching hashing for compatibility. New key encoding rejects it;
  historical encoded keys remain readable. Only this legacy collation consults
  `CompareInfo`, and linguistic operations reject invariant globalization explicitly
  instead of silently becoming ordinal. SQL predicates using it must scan.
- **Decimal as normalized scientific notation** (sign byte, biased base-10 exponent,
  significant digits `+1`, terminator; negatives stored complemented) rather than
  scaled-integer bit tricks. `System.Decimal`'s 96-bit mantissa + scale
  representation is not order-preserving under any fixed-width bit fold without
  rescaling overflow hazards; digit-string scientific form is trivially correct,
  round-trips exactly (trailing zeros normalize away), and its cost is acceptable
  for key encoding.
- **IEEE-754 total-order fold for floats**, with NaN canonicalized to the *positive*
  quiet NaN — .NET's `double.NaN` constant carries the sign bit and would otherwise
  order below negative infinity. Resulting order: −∞ < finite < −0.0 < +0.0 < +∞ < NaN.
- **Zero-escaping for variable-length payloads** (`0x00` → `0x00 0xFF`, terminator
  `0x00 0x00`): keeps escaped-byte order identical to raw-byte order while making
  component boundaries unambiguous — the standard tuple-encoding scheme.
- **Time semantics — one encoding for values, one normalization for identity
  (#1099).** `DateTime` encodes its ticks, then its `DateTimeKind` byte;
  `DateTimeOffset` encodes its UTC instant, then its offset in minutes. Both
  trailing parts exist so rows and wire parameters round-trip exactly, and both
  break ties: values that differ only in kind, or one instant at two offsets,
  encode as different keys. That is the *value* encoding. A key whose byte
  equality must equal SQL equality — an index key, a seek bound, a unique-key
  lock — appends the value's **identity form** instead:
  - `TIMESTAMP` (`DateTime`): identity is the wall-clock ticks alone. The identity
    form is `DateTime.SpecifyKind(value, DateTimeKind.Unspecified)`; no time-zone
    conversion happens (a `Local` 12:00 and a `Utc` 12:00 are the same key, as
    `DateTime.CompareTo` says they are equal).
  - `TIMESTAMPTZ` (`DateTimeOffset`): identity is the instant alone, ordered and
    compared by UTC ticks. The identity form is `value.ToUniversalTime()`
    (offset zero), so the same instant at any offset is one key.

  The component layout is unchanged, so identity keys decode with the ordinary
  reader (as `Unspecified` and `+00:00`), and keys of values already in identity
  form keep their prior bytes. The normalization lives with the consumer that
  defines the equality — the SQL engine applies it on every key path and, since
  keys written before it differ, refuses databases on the older data-storage
  format instead of rebuilding them (Sql DESIGN.md, format rule; upgrades are
  #1152) — not in the writer, because rows and the wire protocol need the
  round-trip bytes.
  Documents, Graph and KeyValuePair key no temporal values today.
- **The reader skips a component without materializing it (`Skip`).** Components
  are self-delimiting, so a caller that does not need one walks past it by its
  tag and its own delimiting: a fixed width, the escaped payload's terminator, or
  the decimal digits' terminator. No string, byte array or digit text is built,
  and the component is checked as strictly as its typed read would check it. The
  SQL engine's rows use it for the component a dropped column left behind: DROP
  COLUMN marks the column dropped and rewrites no row (#1241), so every later read
  of a version written before the drop walks past that component, and a skip that
  allocated the old value would make every scan of the table pay for a column it
  no longer has. (It replaces `BytesConsumed`, which existed only for the row
  splice DROP COLUMN no longer does.)
- `Guid` orders by RFC 4122 big-endian bytes (not SQL Server's segment order).
- **JSON kinds are not key components.** `DatabaseType.Json`/`JsonBinary` exist as
  identities for storage/coercion, but ordering JSON is a model-level semantic; the
  writer exposes no append for them.
- **`DatabaseValueCodec` — one boxed-value bridge, not per-consumer switches.** The
  wire protocol (#852) moves *untyped* values in both directions: a client encodes
  boxed parameter values, the server decodes them, and result rows make the same
  trip in reverse. Both ends need the identical runtime-type→component mapping;
  duplicating the switch in model servers and their `.Client` materializers would let the
  two drift (a wire-corruption class of bug). The codec dispatches on runtime type
  (`Append`), reads self-describing components back boxed (`Read`), and offers
  single-component helpers (`EncodeComponent`/`DecodeComponent`) as the parameter
  payload format. Strings use `Collation.Binary` — these boundaries need exact
  round-trips, never ordering. This is *not* the `DatabaseValue` union (still a
  non-goal below): no value type is introduced, only a mapping.

## Error model

`DatabaseTypeException` is the project root: unknown collation ids, malformed or
truncated key bytes, component-type mismatches, invalid Unicode scalar sequences,
and attempts to encode a non-index-backed collation. Decoding is strict.

## AOT posture

No reflection; the index-backed collations use immutable span-based Unicode tables
with no globalization dependency. Only legacy `Invariant` scan operations use the
runtime invariant `CompareInfo`. `DatabaseKeyReader` is a `ref struct`;
`DatabaseKeyWriter` is reusable via `Reset()`. String transforms allocate their
canonical text and UTF-8 payload.

## Non-goals

- No boxed value union (`DatabaseValue`) yet — planners and catalogs (#173, #175)
  will motivate its exact shape; encoding does not need it.
- No per-language, user-defined, or full linguistic index-backed collations; those
  require a persisted versioning design (#1026).
- No compression or tagless schema-directed encoding (see decision above).

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.

## Debugger inspection convention

Type-system debugger views filter private encoding workspaces. DatabaseKeyWriter exposes its existing Length field-backed getter. The ref-struct DatabaseKeyReader view snapshots only the public IsAtEnd Boolean, retaining no reader/span. Diagnostic keeps its preexisting debugger display exactly; types containing only public/protected data receive no proxy.

Concrete eligible types carry their own concise display and private nested DebugView at the end of the type; an effective inherited display/proxy pair is reused. Projections are public read-only members of that private view and never reveal private/internal data. Empty views use the constant type name. Debugger attributes and nested infrastructure add no public API, instance fields to existing runtime types, storage/wire format change or successful-path work.

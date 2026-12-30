# Assimalign.Cohesion.Database.Types — Design

## Linking the database name rule

`shared/DatabaseNames` supplies the internal rule and its diagnostic sentences. It is the
first shared module that needs both a source item and a resource import. The item links
C# only. `DatabaseNames.targets` also embeds the module's `.resx` in the consuming
assembly and generates the internal message accessor. Within `resources/Database`,
`Directory.Build.targets` imports it for consumers. Outside that area, the SDK task,
IDE database tool and any future consumer need both entries below.

```xml
<ItemGroup>
    <CohesionSharedSource Include="Assimalign.Cohesion.Database.Types" Module="DatabaseNames" />
</ItemGroup>
<Import Project="$(CohesionRepositoryDirectory)resources\Database\Assimalign.Cohesion.Database.Types\shared\DatabaseNames\DatabaseNames.targets" />
```

## Doubles that become decimals

`shared/Numbers` holds the one rule by which an engine or a client turns a float or double
into a decimal: the decimal has the digits the number prints, its shortest text that reads
back as the same number. `0.1` becomes `0.1`, `1d / 3` becomes `0.3333333333333333`.
These are the digits a developer wrote, a JSON writer stores and a SQL CAST reads.

The runtime's own conversion does not fit. Since .NET 11 `(decimal)value` and
`Convert.ToDecimal(value)` return the exact binary value, `0.1000000000000000055511151231` for
`0.1`. Earlier versions kept 15 digits of a double and 7 of a float
([breaking change](https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/11/decimal-biginteger-floating-point-conversions)).
With the exact value a stored `0.1` is not found, and a sum ends in digits that nobody wrote.

| Consumer | Conversions |
|---|---|
| SQL engine | Arithmetic, assignment and CAST to NUMERIC, a grouped result of type NUMERIC |
| Documents engine | Parameters, result rows, distances, search scores, `SQRT` and `POWER` |
| Documents client | Parameters |
| Graph engine | A Decimal `SUM` or `AVG` that also meets doubles |

- Digits past the 28th decimal place are rounded. A result of zero is a plain `0`.
- NaN, the infinities and numbers past a decimal's range raise `OverflowException`. Each caller
  reports it with its own code.
- A whole double below 2^53 and a whole float below 2^24 print their exact digits, so they
  convert directly. All other numbers go through their text, which allocates nothing and takes
  about twice as long as the runtime's own conversion.

## Spatial values and interchange

`DatabaseGeometry` is one sealed value with a `DatabaseGeometryKind`. It owns
an ordered tree of immutable parts. Points and line strings expose a read-only
span of `DatabaseCoordinate` pairs. A polygon's parts are its exterior line string
followed by the interior rings. A multi-geometry restricts the kind of every
member. A geometry collection permits any of the seven kinds. This gives
model code one representation to traverse and one equality and encoding
contract. The SRID belongs to every shape, including rings and empties. A
coordinate uses the reference of its shape.

Coordinates are finite binary64 numbers. Both signs of zero normalize to
positive zero. Equality and hashing include the kind, SRID, order, all positions
and all parts. Topologically equivalent rotations of a ring can therefore
be distinct values. All kinds can be empty. A collection of empty members
has `IsEmpty` true but retains its member structure. Construction copies the
supplied spans. It checks the kind, child types, a common nonnegative signed
32-bit SRID, and cumulative limits before admitting a tree.

`DatabaseGeography` wraps this representation to keep geographic units explicit
at call sites. Its readers default to WGS84, SRID 4326. An explicit zero means
unspecified and is preserved. It rejects other identifiers and checks longitude
from −180 through 180 and latitude from −90 through 90 in every part.
It never wraps, clamps, projects or computes spherical distances.

### Representation and limits

| Resource | Inclusive limit for a complete tree |
|---|---|
| Depth | 32 levels, with the root at level one |
| XY positions | 65,536, including repeated closing positions |
| Parts | 4,096 descendants, including rings and empty members |

Each reader validates the complete input, rejects trailing data, and checks
the budget during descent. Geometry readers require at least two positions
for a nonempty line and at least four, with matching endpoints, for a ring.
Direct construction can retain a short or open path for diagnosis. The
interchange writers and tuple encoder refuse those incomplete structures
with `CK02009` before emitting bytes.
[Database.Types.Spatial](../../Assimalign.Cohesion.Database.Types.Spatial/docs/DESIGN.md)
owns validity, including self-intersections, containment of holes and connected
interiors. Reading a structurally complete shape does not guarantee validity.

- `Parse` and `TryParse` read case-insensitive WKT or EWKT.
  `ToWkt(true)` writes the `SRID=...;` prefix, including zero.
  Invariant round-trip double formatting preserves every finite ordinate.
  The writer uses parenthesized MultiPoint positions and explicit `EMPTY`
  members. The parser accepts both forms of MultiPoint.
- `FromWkb` reads WKB and EWKB. Each geometry header declares its own byte
  order. Flag `0x20000000` adds an SRID. Children inherit it and conflicting
  child identifiers fail. `ToWkb(true)` writes the SRID only at the root.
  Output is little-endian. Two quiet NaNs represent an empty binary point.
  A lone NaN or any nonfinite ordinary position fails. Before allocating a
  path, the decoder checks the remaining bytes divided by 16. Part storage
  grows only after reading each child. Count multiplication cannot wrap.
- `FromGeoJson` and `ToGeoJson` use `Utf8JsonReader` and `Utf8JsonWriter`
  directly. The [RFC 7946 geometry object](https://www.rfc-editor.org/rfc/rfc7946#section-3.1)
  has `type` and either `coordinates` or `geometries`, in either order.
  Empty positions and shapes use empty arrays. Feature wrappers, legacy CRS
  overrides and mismatched payloads fail. Readers accept either winding.
  The writer emits counterclockwise exterior rings and clockwise holes.
  When a reversal is necessary it records the zero-based ring indices in
  the optional [foreign member](https://www.rfc-editor.org/rfc/rfc7946#section-6.1)
  `cohesion:reversedRings`, in traversal order within the Polygon or
  MultiPolygon. This preserves structural equality on a round trip. Readers
  that ignore this member see the same region in standard winding order.
  GeoJSON carries no SRID. Plain WKT, WKB and GeoJSON
  use the caller's fallback identifier, defaulting to zero for geometry.

The readers accept two ordinates only. WKT dimension suffixes, extra
ordinates, ISO WKB offsets 1000, 2000 and 3000 and the EWKB Z and M bits
raise `CK02010`. AOT builds require no serializer metadata.

### Shared components and model admission

`DatabaseType.Geometry` and `DatabaseType.Geography` use decimal tags 22
and 23. A component consists of its tag and one self-delimiting EWKB geometry
including the SRID. The skip path validates structure, ordinates, geographic
ranges and limits without allocating the tree. Spatial descriptors have no
length, precision, scale or array element. Spatial types cannot be array
elements. The byte representation supports transport and structural identity.
It defines no spatial ordering or index semantics.

The existing admission boundaries refuse spatial storage and arguments.
SQL uses `CS05057` for typed columns and parameters and `UnsupportedType` for
compiled schemas. Documents uses `CD02008`, Graph `CG03003` and KeyValuePair
`CV02017`. Blob accepts binary payloads and has no typed column declaration.
Result readers reject spatial columns. The [error registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
lists the shared type conditions.

## One-dimensional arrays

`DatabaseType.Array` has tag 21. Its `DatabaseTypeInfo.ElementType` holds a scalar
descriptor with tag 1 through 19. Null, Vector, Array, Geometry and Geography are invalid element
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
- **A collation defines persisted order.** Files store the identifier of a sealed, built-in
  rule. A reader can resolve it without process configuration. `Binary` (id 0) orders Unicode
  scalars by code point, which gives the same order as comparing their unsigned UTF-8 bytes.
  `CaseInsensitive` (id 2) applies Unicode default simple case folding. `CaseAccentInsensitive`
  (id 3) first decomposes each scalar canonically and removes all `Mn`/`Mc`/`Me` marks. Both
  folding rules then use the same scalar order. Decomposition includes Hangul and excludes
  compatibility mappings. Simple folding uses `C` and `S` mappings, excludes Turkic tailoring,
  and keeps sharp S distinct from `ss`. Marks remain significant under `CaseInsensitive`.
- **Unicode 17.0 data is pinned in source.** Comparison, normalization, hashing and key encoding
  use the same mappings regardless of culture, ICU version or invariant globalization.
  [The generator](../../../../scripts/resources/Database/Generate-CollationUnicodeData.ps1)
  verifies SHA-256 hashes of the official
  [CaseFolding.txt](https://www.unicode.org/Public/17.0.0/ucd/CaseFolding.txt) and
  [UnicodeData.txt](https://www.unicode.org/Public/17.0.0/ucd/UnicodeData.txt) inputs.
  [Unicode License v3](UNICODE_LICENSE.txt) covers the generated tables. A change to Unicode
  behavior requires a new persisted collation identity.
- **All text must be well-formed UTF-16.** ASCII is valid by construction. A vectorized range
  search finds surrogates in other input. Each high surrogate must have a matching low surrogate.
  An unpaired unit raises `DatabaseTypeException` even after a decisive difference in either
  operand. `AppendString` validates before changing the key.
- **Comparison stops at the first unequal scalar.** Binary ASCII uses an ordinal span comparison.
  Otherwise a common-prefix search finds the first different unit. A high surrogate there starts
  a scalar above every BMP character. Two differing low surrogates share a high surrogate, so
  their natural order suffices. Folding skips only complete equal scalars and compares successive
  outputs, including expansions and any surviving suffix after marks disappear. In ASCII only
  `A` through `Z` change, by setting bit 5. No ASCII scalar decomposes or is a mark. `Normalize`
  reuses the input when unchanged and allocates one string for a changed result.
- **The hash covers canonical UTF-16.** Binary and already folded ASCII can feed it directly.
  Other folds use a bounded stack buffer. Four parallel accumulators each take a little-endian
  eight-byte word by XOR, rotation and multiplication. Incomplete groups carry into the next
  buffer. The hash combines the accumulators, the tail and the total code-unit count once, then
  applies the SplitMix64 finalizer. Its low 32 bits supply table slots and successive three-bit
  spill partitions. Fixed constants, explicit byte order and pinned mappings make the result
  independent of process seeds and machine byte order. The hash is separate from persisted key
  bytes.
- **A string key contains the type tag, collation id and canonical UTF-8.** Only ids 0, 2 and 3
  are valid. ASCII converts directly, folding letters where required. Other text encodes as
  complete scalars. `GetSortKey` sizes and fills its result array. `AppendString` writes into
  the reusable writer, reserving room for each `00` to become `00 FF`. Both string and binary
  components end in `00 00`. Equal strings have identical keys. The reader returns canonical
  text and row storage keeps the original spelling.
- **Strict UTF-8.** Typed reads check framing before decoding. Without escaped zeros the reader
  decodes the source span directly. Otherwise it reconstructs the payload before decoding.
  Invalid UTF-8 in a string key, value or array raises `DatabaseTypeException` with `CK02016`.
  An encoded U+FFFD is valid. `Skip` checks each run between zeros in place, since U+0000 can
  only occur between complete scalars. Binary components and bytewise bounds accept arbitrary
  bytes.
- **A decimal key is normalized scientific notation** (sign byte, biased base-10 exponent,
  significant digits `+1`, terminator; negatives stored complemented) rather than
  scaled-integer bit tricks. `System.Decimal`'s 96-bit mantissa + scale
  representation is not order-preserving under any fixed-width bit fold without
  rescaling overflow hazards; digit-string scientific form is trivially correct,
  round-trips exactly (trailing zeros normalize away), and its cost is acceptable
  for key encoding.
- **A decimal value keeps its scale.** `DatabaseValueCodec` writes the decimals of rows,
  arrays and messages in a second form, so `1.50` comes back as `1.50`. After the type tag
  come one byte for the sign and the scale, one for the length, and the 96-bit coefficient
  with its lowest byte first and without high zero bytes. `1234.56` takes 6 bytes instead
  of the key's 10, and writing and reading it allocates nothing. One value has one form, but
  equal numbers of different scale differ, so these bytes are never a key. The first byte is
  0x20 or more, and a key's is 0, 1 or 2: `DatabaseKeyReader` reads and skips both forms.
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
  a decimal's length or terminator. No string, byte array or digit text is built,
  and the component is checked as strictly as its typed read would check it, except
  that a decimal key outside the range of a decimal passes. The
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
and attempts to encode a non-index-backed collation. Decoding is strict. A decimal,
date, time, date-time or date-time-offset component outside the range of its type is
malformed as well: the typed read raises `DatabaseTypeException` for it, never .NET's own
argument or overflow exception, because the bytes come from a file or a peer. `Skip` checks
the shape of such a component and leaves its range to the typed read.

## AOT posture

The collations need no reflection or runtime globalization tables. Types and SQL compile the
stateless `shared/Collation` module. SQL window keys encode a scalar into caller-owned storage.
A Unicode 17 scalar yields at most three surviving scalars after decomposition and mark removal.
U+16D6A reaches the 12-byte UTF-8 bound. Types derives small lookup tables on first use for
non-ASCII text below U+0500 and for pages with no mappings. `DatabaseKeyReader` is a `ref struct`.
`DatabaseKeyWriter.Reset()` retains its buffer. Stack buffers have fixed bounds even for large
values.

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

# Assimalign.Cohesion.Content.Bmff — Design

## Intent and scope

This package implements the ISO BMFF container layer: box identity and headers, bounded payloads,
forward-only reading and writing, and an editable document whose opaque payloads remain lazy.
The baseline is [ISO/IEC 14496-12](https://www.iso.org/standard/83102.html); clause numbers below
use its established box-definition numbering. The [MPEG reference implementation](https://github.com/MPEGGroup/isobmff)
provides an additional cross-check for field grammar. Known FourCCs are
identified by the [MP4 Registration Authority](https://mp4ra.org/registered-types/boxes).
These references define the wire format, not a claim that every media profile is implemented.

The package references Content.Media, which references Content.Binary and the root Content contracts.
MP4 and HEIF profiles belong above BMFF. There is no dependency on codecs, playback, storage,
hosting, reflection, assembly discovery or generated runtime code. NativeAOT compatibility is retained.

## Why the composite model stays

The abstract `BmffBox` and `BmffBoxComposite` bases and one sealed class per box form the
owner's scoped exception to the repository's interface-first rule. The tree represents file order
directly. Each box owns its payload I/O and dispatches operations through `Accept`. The walker
and typed queries inspect the same nodes without merging unrelated field layouts into a generic box.

BmffBoxComposite.Children is an editable IList rather than the former read-only enumeration.
BmffBox derives IsLeaf/IsComposite from the composite base type, including empty containers.
Offset keeps its existing name and means the absolute source header position; Limit is the original
total byte count, not an end position. Both come from Header after loading and never track edits,
relocation or saving. Before loading they retain the constructor-supplied values (zero when omitted).
The writer computes a separate output layout and does not initialize or replace Header. The base
properties stay virtual for existing custom subclasses; package box classes inherit the defaults.
GetPayloadSize and the writer's size plan determine the new serialized size.

The dependencies between access modes and the shared primitives are:

```mermaid
flowchart LR
    Document["BmffDocument"] --> Reader["BmffReader"]
    Document --> Writer["BmffWriter"]
    Document --> Boxes["BmffBox composite tree"]
    Reader --> Registry["Immutable BmffBoxRegistry"]
    Reader --> Binary["Content.Binary"]
    Writer --> Boxes
    Writer --> Binary
    Boxes --> Media["Content.Media"]
    Media --> Binary
    Binary --> Root["Content contracts"]
```

## Three access modes

| Mode | Intended use | Payload behavior |
| --- | --- | --- |
| Reader | Inspect a large file or consume network input | Header first; consume, descend or skip before advancing |
| Writer | Save a tree or emit one fragment at a time | Precompute sizes, then copy payloads without seeking |
| Document | Inspect and edit an ordered tree from a seekable source | Materialize supported metadata; retain media and opaque ranges as BinarySegments |

### Reader

BmffReader.Create borrows a readable stream at its current position. Read reads the next header,
skipping the previous unread payload if necessary. Header is available immediately; accessing Current
materializes that box. Payload exposes an exclusive bounded stream, valid until the reader advances
or is disposed. ReadChildren enters a supported container after its prefix, preserving registry,
limits and absolute positions. Finish the child reader before using its parent again.

Seekable skips reposition the source without reading payload bytes. Forward-only input cannot reach
a subsequent header without consuming the intervening bytes: callers can consume Payload directly,
or Skip/Read drain it through a fixed pooled transfer buffer. The reader never buffers an entire mdat,
free, skip or unknown payload. Accessing Current for these boxes requires seekable input; on a
non-seekable source use Header and Payload instead. A document intentionally requires seekable input.

BmffStream uses ContentSliceStream for reads. Offset is absolute; Position and Length are relative to
the window. Reads return no more than remains, short delivery is legal, nested windows remain inside
their parent, and writes cannot cross the window boundary. Its public ReadChildren method lets a
profile parse a custom prefix from a payload before enumerating that payload's remaining children.

### Writer

BmffWriter computes the complete tree's sizes before emitting its first header. It detects cycles
and excessive nesting. Each model writes only its payload, into a bounded BmffStream. A mismatched
GetPayloadSize/Write implementation fails with InvalidStructure. Profile composite overrides are
honored; their GetPayloadSize can extend base.GetPayloadSize for a custom prefix. Extra profile bytes must precede the ordered children;
relocation derives that prefix length from the declared payload size and child sizes.

New or resized boxes use the ordinary header through uint.MaxValue and the large-size header above
that boundary. Unchanged loaded boxes retain their original header encoding, including a small box
that used a large-size header and a final size-zero box. This preservation exception is necessary for
byte equality. UUID extended types retain their network byte order. A size-zero box must remain last
at top level and cannot move inside a container.

For incremental producers, BeginContainer(type, payloadSize) writes a header and streams directly.
EndContainer verifies the supplied payload count. Omitting payloadSize buffers that container up to
the writer's cap, then emits its computed header and payload. WritePayload copies raw segment bytes,
including any prefix a producer needs. Nested streaming containers are supported. Both forms work
on non-seekable outputs; back-patching is unnecessary and is not implemented. A producer must call
EndContainer for every start; Dispose releases unfinished buffers without emitting them.

SaveAsync and WriteAsync use asynchronous output and BinarySegment copy-through for package boxes.
The retained per-box Read/Write signatures are synchronous: LoadAsync performs synchronous parsing
with cancellation checkpoints, and profile composite/lazy-leaf Write overrides run synchronously even
when invoked by SaveAsync. Calls on a reader, writer, document, model or shared source are sequential.

### Document and ownership

Write-plan prefix materialization uses an exact buffer and a bounded stream over that buffer,
removing expandable-stream growth and the final `ToArray` copy. Zero-length prefixes share the
empty array. Every internal prefix writer still runs and must consume its declared size, including
the zero-length path; unsupported-prefix errors and synchronous profile contracts remain intact
(#1695, within the #1549 performance work).

BmffDocument.Boxes is mutable and ordered. Load captures Source and borrows it by default.
leaveOpen: false transfers source disposal to the document, including on a failed load.
A newly constructed document has no source. The root IContentReader<BmffDocument> and
IContentWriter<BmffDocument> seams are explicitly implemented by BmffReader and BmffWriter.

Readers, writers and BmffStream windows never dispose their supplied stream. Disposing a view does
not drain it. A lazy BinarySegment also borrows its source: keep that source open and byte-stable
through save. Sequential segment reads reposition it; concurrent reads are not supported.

Save relocates supported references as described below, copies lazy ranges through and leaves the output open. Use a separate destination; saving to
the document's own Source is rejected. Other aliases of the source are also unsuitable and remain
the caller's responsibility. The writer does not flush or close caller-owned outputs.

## Headers, identities and full boxes

BmffBoxType keeps the known enum values as raw FourCC codes. ToFourCC and ToBmffBoxType preserve
every bit, including unregistered and high-bit values. The enum's historic spellings are retained.

BmffBoxHeader records type, nullable total size, header size, absolute offset, UUID extended type,
and whether the wire size was zero. Header sizes are 8 or 16 bytes, plus 16 for uuid.
A size-zero header consumes the enclosing input to EOF and is legal only at top level; for a
forward-only input with no known length, TotalSize is null. Such a box necessarily is the last box.
Sizes smaller than the header, children outside their parent and Int64-unrepresentable ends are
rejected before allocating a payload.

BmffFullBox centralizes a byte Version and uint Flags constrained to 24 bits for full leaf boxes.
MovieHeaderBox now uses that shared byte Version. MetaBox and
ItemProtectionBox retain composite inheritance and carry their own byte Version and 24-bit Flags.
Version zero and flags zero are supported for both. ipro also validates its 16-bit protection count
and sinf child types. The strategic field models below use the same version/flags convention.

## Registry and profile extension

BmffBoxRegistry.Default is immutable and built once from explicit delegates for package boxes.
Track-reference type children use their enclosing tref context; they are not global registrations. UnknownBox is selected for arbitrary unregistered FourCCs.
BmffBoxRegistry.CreateBuilder copies the defaults; new BmffBoxRegistryBuilder starts empty.
Register adds or replaces a factory; Build freezes a snapshot unaffected by later builder changes.
Registering a default deferred type opts into the replacement parser.
RegisterSampleEntry registers an explicit stsd factory as well as a standalone entry factory.
Ordinary default registrations never interpret coincident sample-entry FourCCs.

Factories receive the validated BmffBoxHeader and must return a matching BoxType. They do not
receive arbitrary wire sizes before header validation. There is no reflection or assembly scanning.
The reader propagates the chosen registry into nested containers.

A buffered profile leaf implements Read, Write and GetPayloadSize and may derive from BmffFullBox.
It reads only its bounded payload and must consume all buffered bytes. Report unsupported versions
or flags with ContentFormatException(Unsupported), and malformed fields with the appropriate
format code and absolute offset. A profile composite can parse/write its own prefix and then call
the base child traversal. For header-only streaming of a profile-specific prefix, consume that
prefix from Payload and call BmffStream.ReadChildren; the built-in reader's ReadChildren knows the
prefix grammar of the package's own containers.

A profile with opaque bytes derives from BmffBoxLazyLeaf. Its Read captures Payload as a borrowed
BinarySegment over the seekable source, with no payload-sized allocation. Write copies it through.
ReadPayloadBytes is a protected opt-in materializer; it checks the originating reader's buffer cap
before allocation. Typed accessors and small-prefix parsing belong to the subclass. Lazy leaf
Write overrides run synchronously during SaveAsync with bounded streaming and cancellation checks.

## Unknown and deferred preservation

Lenient mode preserves unregistered types and registered models that cannot parse their
version/flags. UnknownBox retains the raw type, original header, BinarySegment payload and
PreservationReason. The default registry marks deferred models unsupported without calling their
deferred parsers. Only ContentFormatException(Unsupported) selects preservation; other errors
are not swallowed.

Strict mode rejects unregistered/deferred types when their header is encountered and rejects
unsupported versions when materialized. Header-only scanning does not inspect supported boxes'
version fields. On forward-only sources, preservation means leaving the bounded payload available
to the caller; it does not create an in-memory substitute.

Implemented structural models: moov, trak, mdia, minf, stbl, dinf, edts, udta, mvex, moof, traf, mfra,
meta, ipro, sinf, schi, tref, meco and paen. The `ftyp` model reads and writes the brands and
minor version. The `free`, `skip` and `mdat` boxes preserve their bytes lazily. SkipBox is a leaf.
TrackReferenceBox and SchemeInformationBox are composites. fiin has its own counted field
grammar, so it remains deferred.

## Limits and error codes

The reader defaults to a 16 MiB buffered-leaf limit, 1,000,000 table entries and depth 64
(top-level depth zero).
The writer defaults to the same buffer and depth limits. Declared payload lengths are checked
before rentals or arrays; media and opaque segments do not consume the materialization budget.
Transfer buffers are fixed-size pooled buffers, independent of payload length. A document allocates one node per box, and supported metadata allocates bounded field arrays.
Media and opaque segments remain lazy. Limits are per leaf/table rather than a total document cap.

| Code | Meaning in this layer |
| --- | --- |
| Truncated | Partial header, missing full-box prefix or an early payload end |
| InvalidStructure | Size smaller than header, child beyond parent, nested/nonfinal zero size, child-count mismatch, incomplete parser/writer or cyclic tree |
| LimitExceeded | Buffered-payload cap, nesting cap or unsupported numeric size range |
| Unsupported | Strict unknown/deferred handling, unsupported version/flags, or attempting lazy materialization on non-seekable input |
| InvalidValue | Available to profile parsers for invalid field values |

Malformed wire input uses `ContentFormatException` with a required code and absolute byte
position. For an invalid box tree, traversal and writing report the repeated box's offset
for a cycle and a null position for a missing node. Argument exceptions and
`InvalidOperationException` represent API misuse, such as invalid options or consuming a payload
twice. Package-authored exception text is generated from `Properties/ErrorMessages.resx`.

## Strategic field models

The first wave parses and writes mvhd, mehd, trex, tkhd, elst, mdhd, hdlr, vmhd, smhd, nmhd, hmhd,
dref with url / urn entries, stsd, stts, ctts, stss, stsz, stz2, stsc, stco, co64, sdtp, sbgp, sgpd,
subs, mfhd, tfhd, tfdt, trun, tfra, mfro, cprt, xml / bxml, pitm, iloc, iinf / infe, pdin, frma
and schm. Existing structural containers, including full-box meta, remain composites.
dref, stsd and iinf now also derive from BmffBoxComposite; their entry count comes from Children.
stsd resolves registered entries through the active registry, preserving the reader's limits and
depth. Unregistered sample entries stay opaque even in strict mode; registered unsupported
versions follow the usual strict/lenient policy. No second reader pass is required.

Track-reference lists for hint, cdsc, hind, dpnd, ipir, mpod and sync are interpreted only inside
tref. The container is a `TrackReferenceBox` and each recognized list is a `TrackReferenceTypeBox`.
Other reference types remain opaque. Both the list model and the `UnknownBox` that preserves an
opaque list have their own [visitor overloads](#visitor-dispatch).

All mutable leaf models retain bytes following the defined fields. Counted containers retain the
suffix after their declared children; uncounted containers must contain complete child boxes.
Versions, optional-field flags, reserved values, widths, raw text bytes and compact-size padding
retain their wire representation. Numeric times are unsigned seconds since the 1904 epoch, not
DateTime, and fixed-point values use Content.Binary types. Callers select versions explicitly.

Large tables use primitive arrays or arrays of nested value-type entries. MaxTableEntryCount
defaults to 1,000,000, including the implicit count in constant-size stsz and fieldless trun.
Every count is checked against the remaining wire bytes, entry limit and cumulative per-leaf
decoded array/string byte budget before allocation; the byte budget is MaxBufferedPayloadSize.
Nested subs/iloc arrays consume the same leaf budget. The input rental is separately bounded by
MaxBufferedPayloadSize. Each counted child list is count-limited without buffering child payloads.

sgpd v1/v2 preserves descriptions as byte arrays. v0 knows fixed lengths for roll/prol (2 bytes)
and rap / sync / tele (1 byte); other nonempty v0 descriptions preserve the entire box.
infe v2/v3 supports typed item identities, names and mime/uri fields; v0/v1 remains opaque.
iloc v0-v2 retains 0/4/8-byte offset, length, base and index widths and all construction methods.

Still deferred: fecr, fiin, segr, fpar, gitn, ipmc, imif, mere, stdp, padb, stsh and tsel.
Other unregistered boxes and codec sample entries remain opaque. Earlier structural meco, paen
and ipro support is retained. MP4/HEIF profile semantics, codecs, sample indexing and decryption
are outside this package.

TrackBox loses its misplaced Version, Flags, TimeScale, Duration, Rate, Volume, Reserved,
Matrix, PreDefined and NextTrackID properties.
Their applicable wire fields live on mvhd, tkhd or mdhd.

## Field encodings and validation

The encoded Version is retained and selected explicitly by callers; writers never silently
downgrade it. Values that do not fit the selected width fail with InvalidValue. Relocation alone
can widen a location encoding, because preserving a now-overflowing reference would corrupt it.

| Models | Version / field rules |
| --- | --- |
| ftyp | `FileTypeBox.MinorVersion` maps to `minor_version`, a big-endian unsigned 32-bit integer between the `MajorBrand` and `CompatibleBrands` FourCCs (ISO/IEC 14496-12 § 4.3). |
| mvhd, tkhd, mdhd | v0 creation/modification/duration fields are 32 bits; v1 uses 64 bits. Timescales and track IDs remain 32 bits. Nonzero timescales/track IDs are required. |
| mehd, tfdt | v0 duration/decode time is 32 bits; v1 is 64 bits. |
| elst | v0 duration/media time is unsigned/signed 32 bits; v1 is unsigned/signed 64 bits. Only -1 is a legal negative media time. Rate halves retain their signed 16-bit representation. |
| ctts, trun | v0 composition offsets are unsigned 32 bits; v1 offsets are signed 32 bits, exposed as long to cover both domains without loss. |
| stsz | A nonzero SampleSize uses SampleCount without an entry array. With SampleSize zero, Entries supplies the emitted count and individual sizes. The declared wire count is checked even for a constant-size table. |
| stz2 | FieldSize is 4, 8 or 16 bits. Sizes must fit, and an odd four-bit table retains its final padding nibble. |
| stsc, stss | One-based chunk/sample indices are ordered; stsc requires positive samples-per-chunk and description indices. |
| tfhd | Flags 0x1, 0x2, 0x8, 0x10 and 0x20 control nullable base, description, duration, size and sample-flags fields. 0x010000 and 0x020000 retain duration-is-empty/default-base-is-moof semantics. Explicit base and default-base-is-moof cannot coexist. |
| trun | 0x1 and 0x4 control nullable data offset and first-sample flags; 0x100/0x200/0x400/0x800 control per-sample duration/size/flags/composition offset. First-sample flags and per-sample flags are mutually exclusive. Absent per-sample fields are ignored by the writer. |
| tfra | v0 time/moof offset is 32 bits; v1 is 64 bits. Traf, trun and sample number widths remain explicitly 1-4 bytes. |
| sbgp, sgpd | sbgp v1 adds GroupingTypeParameter. sgpd v1/v2 adds DefaultLength (zero means each entry has a length); v2 also adds DefaultSampleDescriptionIndex. v0 requires a known fixed-size group grammar. |
| subs | v0 subsample sizes are 16 bits; v1 uses 32 bits. All 24 flags and codec-specific parameter bits are retained. Nested arrays share the leaf allocation budget. |
| iloc | v0/v1 item IDs/counts are 16 bits; v2 uses 32 bits. v1/v2 carry construction methods and optional extent indices. Numeric widths are 0/4/8 bytes. v0's reserved index-size nibble is retained. |
| pitm, iinf, infe | pitm v0 has a 16-bit item ID and v1 a 32-bit ID. iinf v0 has a 16-bit count and v1 a 32-bit count. infe v2/v3 IDs are 16/32 bits; item types, names, mime content fields and uri type strings are exposed. |
| dref, stsd, iinf | EntryCount reflects Children. Declared counts are checked before creating entries; the suffix after the final counted child is preserved. |
| url / urn, schm | Flag 1 controls self-contained data references or a scheme URI respectively. External url stores a location; urn stores name and location. |
| meta, cprt, hdlr, XML and protection | Full-box prefixes are retained. mdhd/cprt expose both packed language bits and decoded ISO-639-2/T text. hdlr, xml, cprt and optional URI/MIME fields retain raw null-terminated UTF-8 bytes until assigned. bxml remains binary data. frma stores the original FourCC; sinf/schi retain ordered child structure. |

Other first-wave full boxes use version zero. Unknown versions or flag bits produce Unsupported,
which lenient loading preserves as UnknownBox. Only documented flag bits are accepted
(tkhd: 0xf, vmhd: 1, infe: 1, and the masks above). Reserved/predefined bytes and matrix words
are editable and re-emitted verbatim. UTF-8 getters decode text without changing its original bytes;
this layer does not validate XML, codecs, MIME semantics, language registry membership or encryption.

## Parsed-byte preservation

An unmodified parsed model emits the original bytes: header width, version, optional-field flags,
reserved fields, length widths, raw strings, array order, padding and the suffix after defined fields.
There is no dirty flag or opaque replacement for understood fields: the model writes the encoded
values directly. Reading a property does not canonicalize it. Assigning a text property intentionally
re-encodes that value as UTF-8. Unknown boxes and sample-entry payloads copy through lazily.

Uncounted composites have children through the end of their payload, so an incomplete child header
is malformed, not a suffix. Unsupported versions preserve the whole box instead of guessing a field
boundary. Byte identity does not imply codec validity; the MP4/HEIF profiles own those constraints.

## Relocation and mutation

BmffDocument.RelocateMediaOffsets(outputOffset: 0) measures the edited tree and updates references
from the last loaded or successfully planned layout. Save and SaveAsync call the operation before
writing; seekable output uses its current position, and forward-only output starts at zero.
New documents establish their initial layout without shifting caller-authored references.
Keep new references in the previous layout's coordinates until relocation runs.

The operation updates:

- stco/co64 addresses inside retained mdat payloads; stco becomes co64 on overflow, carrying its
  flags and preserved suffix. Addresses outside those mdat ranges stay unchanged. Chunk data references are assumed local;
  codec sample-entry parsing is needed to distinguish external track data references.
- iloc method-0 entries with data_reference_index zero: both the base and effective
  base-plus-extent addresses move. A zero base with absolute extent offsets is supported.
  Widths grow from zero to four or eight bytes as necessary. Methods 1/2 and external entries
  stay unchanged.
- sidx first_offset relative to the end of the index and every 31-bit referenced span, including
  index-to-index references; version zero promotes when its first offset exceeds UInt32.
- saio v0/v1 offsets: absolute in sample tables; relative to the tfhd base in fragments. Explicit,
  default-moof and first-traf implicit bases are supported. Auxiliary bytes may live in mdat or
  a retained opaque box such as senc. Version zero promotes when an offset exceeds UInt32.
- Explicit tfhd base_data_offset values inside moved mdat or at retained moof starts.
- trun data_offset relative to an explicit tfhd base, default-base-is-moof, or the first traf's
  implicit moof base. Moving a moof/mdat pair together leaves the relative offset unchanged;
  rebuilding moof or changing its distance to the data updates the signed offset.
- tfra moof_offset values matching retained moof starts, promoting version zero to one when
  necessary; mfro.mfra_size when its enclosing mfra changes size.

Size changes from promotions can move media again. Planning repeats until positions and sizes
stabilize; all reference calculations use the original checkpoint rather than accumulating deltas.
Successful calls checkpoint the new layout, so repeated saves do not apply deltas twice.
Failures restore reference arrays, widths, versions and promoted child replacements. The caller's
structural edits remain in place. Source segments and original Header/Offset/Limit never change.

Removing or shortening a referenced mdat without a payload map fails with InvalidStructure.
A profile that compacts data first replaces the payload and calls the RelocateMediaOffsets overload
with a pure payload-relative mapping callback. The callback distinguishes byte addresses from
exclusive end boundaries and returns a negative value for erased targets. All supported reference
rules share this map; method-1 iloc offsets also use their sibling idat map. The caller restores
payloads if planning fails; BMFF restores reference fields. HEIF uses this seam for physical erasure.
Relative offsets outside Int32 fail with InvalidValue. Opaque offset-bearing standard boxes and
implicit previous-traf
bases after the first traf fail with Unsupported if the layout changes. The operation does not
interpret codec/sample-entry fields or arbitrary unknown references. Unregistered profile-specific
indexes require explicit reference rules before changing those layouts.

RegisterRelocation contributes one capture callback per FourCC. A loaded document retains the
immutable registry. Capture reads checkpoint fields without mutation and returns apply and restore
callbacks. Apply receives IBmffRelocationContext for absolute mapping and old/new box positions;
it may run repeatedly and must always calculate from captured values. Restore undoes every mutation
if any rule or layout pass fails. Rules also run inside registered sample entries, and an explicit
rule replaces the built-in rule for that FourCC.

The registry creates internal `BmffSegmentIndexBox` (sidx) and `BmffAuxiliaryOffsetsBox` (saio)
models. The relocator is the only consumer of their packed references and auxiliary offsets.
It resolves them against the document layout and restores them if planning fails. Profiles
delegate that work to BMFF and can locate either box by FourCC to inspect its header.

Reordering, adding and removing children preserves list order and recomputes every ancestor size.
The existing writer switches any oversized ancestor to a large-size header without reading media.

## Profile usage

MP4 registers thirteen sample-entry factories with RegisterSampleEntry and eleven opaque
configuration factories with Register. HEIF registers lazy hvcC/av1C/idat and a colr leaf that
reads its small prefix while retaining ICC bytes as a segment. Neither profile needs an empty
composite or a second reader pass. Typed prefix fields remain the profile's responsibility.

RegisterRelocation and IBmffRelocationContext let a profile contribute rules for its own sealed
box types. Context instances belong to one apply callback and must not be retained.
All operations and shared-source access remain sequential.

Configuration boxes are lazy leaves with payload access. The abstract lazy base follows the
owner's composite-model exception. The relocation context uses the repository's interface-first
convention.

## Verification

The golden corpus is generated in code by the package writer, with provenance in
tests/TestObjects/BmffGoldenFixtures.cs: progressive video/audio MP4-shaped data, the same file
after fast-start relocation, two moof/mdat pairs with mvex and mfra, and HEIF-shaped meta/iloc/iinf.
These are structural fixtures with numbered sample bytes, not codec-conformance media.
Every golden loads/saves identically; chunk references resolve the same bytes for both tracks,
fragment indexes resolve both fragment payloads, and HEIF item extents survive metadata growth.

Malformed cases include every strategic ordinary header truncation, every full-box-prefix
truncation, table counts exceeding payloads, stsz unsigned-count overflow, v1 elst media times
below -1, invalid packed field widths, impossible child bounds, nesting and allocation limits.
Unknown children are interleaved at every progressive-file container level. Flags are checked
across every valid tfhd/trun presence combination; independent field vectors cover signedness
and compact-table padding. Profile prefix sizes participate in relocation as well as writing.

Portable xUnit/Shouldly fixtures are authored in tests/TestObjects without downloaded media.
The Stage 2 corpus covers bounded streaming, headers, registry extension, ownership and lazy
40 GiB media. BmffModelTests exercises every strategic field model and labels each case with its
ISO/IEC 14496-12 clause, including independent composition-offset and packed-language checks.

The extension tests cover lazy 40 GiB profile payloads, deferred materialization caps, contextual
sample-entry dispatch, inherited depth limits, sidx/saio v0/v1 preservation, nested index sizes,
width promotion, absolute and fragment-relative auxiliary addresses, and transactional custom
rules. MP4 fixtures verify fast-start sample and auxiliary bytes; HEIF fixtures exercise payload
compaction, partial sharing and rollback. These are container checks, not codec certification.

## Primary traversal

BmffBoxWalker and BmffQueryExtensions are the primary traversal API (O-C5). The walker visits
any box or document in depth-first order, including unknown and profile boxes, with enter/leave
callbacks carrying the node, zero-based depth and a borrowed read-only FourCC path. SkipSubtree
still receives a matching leave; Stop ends immediately without unwinding callbacks. The walk is
iterative, keeps only ancestor frames, rejects cycles and defaults to a maximum depth of 64.
Copy a callback path before retaining it. Do not edit child lists during traversal.

`Children<T>` queries direct children; `Descendants<T>`, FindAll and First/FirstOrDefault search
in preorder. Composite queries exclude their receiver; document queries include top-level boxes.
FindAll and First/FirstOrDefault accept BmffBoxType or FourCC, including unregistered values.
Queries are lazy and bounded by depth, so first-match queries stop without visiting later trees.
Their depth is measured from each direct child, starting at zero. No query reads a lazy payload.

## Visitor dispatch

Use `Accept` to select an operation by concrete box model. `IBmffBoxVisitor` performs an action
and `IBmffBoxVisitor<T>` returns a result. Every public concrete model in Content.Bmff overrides
both forms of `Accept` and calls `visitor.Visit(this)`. Adding a public model requires a matching
overload on both interfaces and a virtual overload on `BmffBoxVisitor<T>`. This includes models
with deferred parsers. A box preserved during loading dispatches to `Visit(UnknownBox)` regardless
of its FourCC.

The base `BmffBox.Accept` methods call `Visit(BmffBox)`. The internal sidx and saio models inherit
that fallback because public interfaces cannot name internal types. Profile boxes inherit it
because Content.Mpeg and Content.Heif depend on Content.Bmff and BMFF cannot reference them.
Walker callbacks still receive the concrete profile nodes and typed queries can select them.

Each overload on `BmffBoxVisitor<T>` calls `VisitDefault` directly. By default it recursively
visits composite children in order, discards their results and returns `default(T)`. Override
`VisitDefault` for shared behavior or a typed overload to control how one model is processed.
Use the walker when traversal needs depth limits or cycle detection.

On 2026-10-16 the owner chose the walker and typed queries for primary traversal and froze
the visitor signatures. On 2026-12-16 the owner reversed the freeze so that each public BMFF
model can expose its fields to visitors through a typed overload. The traversal choice stands.

## Tree inspection

BmffTreeFormatter.Write accepts a box or document and a borrowed TextWriter; Format returns a
string with LF endings. Both use the bounded walker. Each line records FourCC, absolute source
offset, original total size, large-size/size-zero markers, shape, full-box version/flags and current
key fields. UnknownBox is explicitly marked unknown and preserved, with its preservation reason.
Lazy payloads show only their segment lengths. Unloaded boxes are marked and never measured by
calling a writer, so inspection does not initialize headers or compute edited output sizes.

The protected WriteDescription(TextWriter) hook lets each box append already materialized fields.
BmffFullBox supplies version/flags; overrides call the base and append fields with a leading space.
Hooks must not read payloads or mutate the tree. Numbers use invariant culture; control characters
are escaped to keep one physical line per box. MP4 opaque full-box prefixes (esds/vpcC) are labeled
lazy rather than decoded for display. HEIF reference descriptions inspect the retained memory prefix
without triggering array decoding; ICC profiles and configuration records remain untouched.

## Debugger inspection

The common DebuggerDisplay on BmffBox uses the raw FourCC, source offset and original header
size, with a child count for composites or a lazy marker for opaque payloads. Large totals are
shown in GiB; other totals use invariant digit grouping. Unloaded and preserved models are marked.
The composite debugger proxy exposes the existing Children list without copying or enumerating it.
Neither display evaluates field descriptions, writer size plans or payload accessors.
Concrete composite boxes inherit the existing base display and composite proxy instead of declaring
their own debugger attributes or views. Other concrete box types that need to filter private/internal
state use a private nested DebugView at the bottom of their declaration, projecting public/protected
state without forcing lazy payloads. A type without nonpublic state to filter uses the normal view.

## Inspection examples and extension contract

See [OVERVIEW](OVERVIEW.md#traverse-and-inspect-a-tree) for traversal examples and fixture output.

A profile implements protected override void WriteDescription(TextWriter writer), calls base, then
appends fields preceded by a space. Inside BMFF the override is protected internal. The hook is
for already materialized state only; arbitrary custom overrides must uphold the no-I/O/no-mutation
contract. Opaque full-box prefixes remain lazy. Large-size and size-zero mark header encodings;
a loaded size always describes the source, even when current fields would serialize differently.

A fixture subtree excerpt illustrates the header and field split:

```text
moov @0x201A size=982 children=3
  mvhd @0x2022 size=108 version=0 flags=0x000000 timescale=1000 duration=4000 next-track-id=3
```

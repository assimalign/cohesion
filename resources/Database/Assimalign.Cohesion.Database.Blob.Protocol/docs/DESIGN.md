# Assimalign.Cohesion.Database.Blob.Protocol design

This independently consumable contract library owns Blob framing payloads, validation and transferred values. It references only shared Database.Protocol. The engine and client use the same CLR DTO types and family singleton; there are no duplicate DTOs or type forwarders. Model request, planner, executor, catalog, storage and server state remain engine-owned.

The arrows show references:

```mermaid
flowchart LR
    Engine["Database.Blob"] --> Wire["Database.Blob.Protocol"]
    Client["Database.Blob.Client"] --> Wire
    Wire --> Shared["Database.Protocol"]
```

Span-based codecs enforce payload limits and support trimming and NativeAOT. This assembly
defines the `ProtocolMessageFamily` once. `BlobProtocolTransfer` handles bounded stream and
frame transfer and acknowledgements for both peers. The engine owns storage publication,
the container catalog, write options and server lifecycle.

## Message identifiers and protocol version

The endpoint uses protocol 4.0. Startup and handshake Ready each carry a mandatory
counted capability list. The agreed list is empty. An incompatible
version receives UnsupportedVersion before authentication.
Blob supports container listing (75–76) and statistics (77–78) on every connection.

| Byte | Message | Payload |
| --- | --- | --- |
| 64 | `Read` | Container and blob name |
| 65 | `Write` | Container, blob name and overwrite byte |
| 66 | `TransferStart` | Declared byte count and content type |
| 67 | `Chunk` | 1–65,536 content bytes |
| 68 | `TransferComplete` | Actual byte count |
| 69 | `ChunkAcknowledgement` | Cumulative accepted byte count |
| 70 | `Delete` | Container and blob name |
| 71 | `GetProperties` | Container and blob name |
| 72 | `List` | Container and blob name prefix |
| 73 | `Properties` | One blob's catalog metadata, ending with its content CRC-32C |
| 74 | `OperationComplete` | Nonnegative big-endian Int64 result count |
| 75 | `ListContainers` | Empty |
| 76 | `ContainerProperties` | Container name, UInt8 owner, and owning schema name when the owner is `1` |
| 77 | `GetContainerStatistics` | Container name |
| 78 | `ContainerStatistics` | Int64 blob count, Int64 total content bytes, and Int64 last-modified UTC ticks for a positive count |

`BlobPropertiesMessage` ends with the CRC-32C of the complete blob as a big-endian UInt32.
To verify a download, process the concatenated `Chunk` payloads in order, excluding frame headers
and metadata. Use Castagnoli with reflected polynomial `0x82F63B78`, initial value `0xFFFFFFFF`
and final XOR `0xFFFFFFFF`. The ASCII bytes `123456789` give `0xE3069283`.

`ListContainers` is a client request for the handshake database. The server sends one
`ContainerProperties` frame per visible container in ordinal name order, followed by
`OperationComplete` with the number of rows sent. An empty catalog sends completion with zero.
Names use a positive big-endian Int32 UTF-8 byte length, followed by that many bytes, up to
65,535 bytes per name. Owner `0` means `Adhoc` and ends the row. Owner `1` means `Schema` and
requires a nonblank owning schema name. Invalid UTF-8, invalid lengths or owners, truncation
and trailing bytes are protocol violations.

| Frame example | Hex including the five-byte header |
| --- | --- |
| Request | `00 00 00 00 4B` |
| `é`, `Adhoc` | `00 00 00 07 4C 00 00 00 02 C3 A9 00` |
| `λ`, `Schema`, `dβ` | `00 00 00 0E 4C 00 00 00 02 CE BB 01 00 00 00 03 64 CE B2` |
| Two rows complete | `00 00 00 08 4A 00 00 00 00 00 00 00 02` |

`GetContainerStatistics` uses the same name encoding as `ContainerProperties`. The server sends
one `ContainerStatistics` frame and `OperationComplete` with count one. All three statistics fields
are big-endian. A zero blob count requires zero bytes and a 16-byte payload. A positive blob count
allows zero-length blobs and requires a 24-byte payload with a timestamp in the .NET UTC tick range.
Negative counts or lengths, invalid ticks, truncation and trailing bytes are protocol violations.

See the [Blob wire family](../../Assimalign.Cohesion.Database.Blob/docs/DESIGN.md#blob-wire-family)
for the baseline payload layouts.

## Blob diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

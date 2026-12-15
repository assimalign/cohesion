# Assimalign.Cohesion.Database.Blob.Protocol

Shared Blob wire contracts for the remote client and engine. The package owns the message codecs,
transferred values including `BlobContainerProperties` and `BlobContainerStatistics`, and the Blob
protocol family. Consumers import `Assimalign.Cohesion.Database.Blob.Protocol` and explicitly select an
engine only for embedded or server work.

See [DESIGN.md](DESIGN.md) for ownership and dependency boundaries.

## Blob diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

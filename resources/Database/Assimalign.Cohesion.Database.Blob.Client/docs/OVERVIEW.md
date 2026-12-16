# Blob wire client

`Assimalign.Cohesion.Database.Blob.Client` provides typed uploads, downloads, deletion,
properties, blob prefix listing, container discovery and container statistics over the Blob wire family. It targets .NET 11 and NativeAOT,
uses explicit binary codecs, and requires neither reflection nor Microsoft.Extensions.

`BlobClient.Create` composes `DatabaseConnectionSettings` and an `IDuplexConnectionFactory`.
The shared `Database.Client` owns dialing, authentication, framing, and connection pooling;
this package owns Blob exchanges and the streaming API. The application supplies the
transport factory. Database and container provisioning remain server-side engine operations.

```csharp
await using var client = BlobClient.Create(new BlobClientOptions
{
    Settings = settings,
    ConnectionFactory = connectionFactory,
});
await using var connection = await client.ConnectAsync(cancellationToken);

await foreach (BlobContainerProperties container in connection.GetContainersAsync(cancellationToken))
{
    Console.WriteLine(container.Name);
}
long committed = await connection.UploadAsync("images", "cover", source,
    contentType: "image/png", cancellationToken: cancellationToken);
await using (Stream download = await connection.DownloadAsync("images", "cover", cancellationToken))
{
    await download.CopyToAsync(destination, cancellationToken);
}
BlobProperties? properties = await connection.GetPropertiesAsync("images", "cover", cancellationToken);
BlobContainerStatistics statistics = await connection.GetContainerStatisticsAsync("images", cancellationToken);
await foreach (BlobProperties item in connection.GetBlobsAsync("images", "covers/", cancellationToken))
{
    Console.WriteLine(item.Name);
}
bool deleted = await connection.DeleteAsync("images", "cover", cancellationToken);
```

`GetContainersAsync` streams the names and ownership of containers in the connection's database,
in ordinal name order and from the server session's snapshot. `Owner` is `Adhoc` or `Schema`.
`OwningSchema` is null for ad hoc containers. Container creation and drop are in-process engine operations.
`GetContainerStatisticsAsync` walks the named container's blob catalog under the session snapshot.
The result carries the visible blob count, total content bytes and latest modification time.
`LastModified` is null for an empty container.

Uploads read from the source's current position and leave it open. The source need not seek
or expose a length; use `length: -1` when the remaining length is unknown. A nonnegative
length must match exactly. `overwrite: false` rejects an existing name. Upload success means
the server acknowledged commit of its own transaction or completion of the write in the host's
open transaction.

Downloads return a nonseekable read-only stream after validated transfer metadata arrives.
Read it to EOF and dispose it. Content is held in a bounded queue of 64 KiB chunks; neither
the client nor the server needs an object-sized buffer. Content larger than available memory
requires file-backed server storage. Both synchronous and asynchronous reads are supported.

One connection admits one exchange at a time. A live download or listing can hold its
exchange while waiting for the consumer. Dispose streams and enumerators before starting
another operation. Dispose rented connections before the client; healthy connections return
to the shared pool. Disposing a connection cancels and waits for its current exchange.

`BlobClientException.Code` preserves a server's stable `ProtocolErrorCode`; local truncation
or malformed frames map to `ProtocolViolation`, a failed dial in `ConnectAsync` maps to
`ConnectionFailure` (the transport's exception stays inside), and other transport failures map
to `Internal`.
Every failed Blob exchange closes its connection, including rejected metadata operations.
If an older server omits the capability for `GetContainersAsync` or `GetContainerStatisticsAsync`,
the client reports `BlobClientException.IsCapabilityMissing` before sending the request and keeps
the connection usable. Rent a fresh connection after a failed exchange. Missing blob metadata
returns null, deletion of a missing object returns false, and downloading a missing object throws.

The token passed to `DownloadAsync` remains active after that method returns. A canceled
`ReadAsync` token cancels the entire download. Early stream or listing disposal aborts an
unfinished exchange. Server errors and truncation after download startup surface on reads;
they remain failures on subsequent reads and cannot become successful EOF. Bytes already
read before a later error are unverified partial content and must be discarded by the caller.

An interrupted upload before complete reception is rolled back and cannot expose a partial
object. Cancellation or connection loss after the server commits but before its acknowledgement
arrives has an uncertain outcome: the complete object may have been published. The protocol
does not provide exactly-once retry or a way to resolve that acknowledgement race.

See [DESIGN.md](DESIGN.md) for queue, pooling, and failure details, and the
[Blob engine wire specification](../../Assimalign.Cohesion.Database.Blob/docs/DESIGN.md#blob-wire-family)
for payload layouts.

## Blob diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.

## Host transaction refusal evidence

An upload refused because its container is absent sends `CB01001: message` in
the existing Error frame. The host transaction retains the original unprefixed, structured
`CB01001` abort cause; its later commit reports `CB04001`, preserves that cause instance and
commits nothing. Repeated commit after terminal session cleanup retains the same cause.
`BlobClientException.Diagnostics` remains empty under the existing Blob wire contract.

## Debugger inspection (#1470)

Client debugger inspection uses captured metadata and constant capabilities without touching the connection or download stream.

Eligible types follow the [Database conventions](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md) debugger display/proxy rules. Views are private and read-only; inspection does not change the public API, execution paths, error contracts, storage formats or protocol bytes.

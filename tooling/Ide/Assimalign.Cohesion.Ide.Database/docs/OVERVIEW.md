# Database tool

`Assimalign.Cohesion.Ide.Database` implements the [query tool contract](../../Assimalign.Cohesion.Ide/docs/OVERVIEW.md)
for the [IDE host](../../Assimalign.Cohesion.Ide.Host/docs/OVERVIEW.md). It uses Database clients over TCP
to work with a running program. The tool supplies tree nodes, forms, result panels and document
instructions. An IDE shell renders them and owns any saved settings.

Expand **Running locally** to find a Database program running in `Local` on your machine.
The IDE checks for running programs every two seconds. **Refresh** checks immediately.
Choose an engine and one of its databases. The list of databases is what the program had
open when it started, so a database created later shows after a restart.

To add a connection manually, choose **Connections → Add connection**.
Give the connection a name, the program's endpoint,
the model and the database name. The port defaults to 5740 and the principal defaults to
`anonymous`. Expanding a connection reveals the selected database. The first operation that needs
the server opens the network session.

| Model | Available operations |
| --- | --- |
| Sql | Open a SQL document, browse Tables and Views under each schema, or select the first 100 rows. |
| Documents | Open an OQL document, browse collections with sampled fields and indexes, or select the first 100 documents. |
| Graph | Open a GQL document and inspect values or paths. |
| KeyValue | Scan by prefix, inspect a full value, put or delete a key, and check ETags. |
| Blob | Expand the database to list containers and view their ownership, or open a container by name. Upload several files, list blobs by prefix, and inspect, download or delete a blob. |

On a Blob container, choose **Upload files...** to open the file picker. In **Browse blobs**,
use **Upload files** to set an optional name prefix and content type before choosing files.
The tool asks once when the batch includes existing names. You can replace all, skip existing
blobs or cancel the batch. The list refreshes after an upload started there.

The editor checks syntax, colors query text and offers keywords in SQL, OQL and GQL.
Colors for built-in functions, aliases and literals work offline. Catalog names gain
colors on the next classification after browsing or IntelliSense loads them.
Open a query from the tree to get suggestions from that connection's catalog. OQL suggests fields and
nested members from the first FROM collection. Hover over a SQL table or
column for types, or a graph label or relationship type for its property keys.

Run a selection or an entire query document. Results include tables and messages with ranges
in the original document. Statements share the connection's session and run in order.
Execution stops after the first error unless the request enables continuation.

The tool is compiled into the native host. It has no independent package or installation step.
The [design](DESIGN.md) covers settings, commands, session lifetime and wire limitations.
The test project runs the host against real loopback Database servers. From the repository root,
after the usual build tasks have been built, run

```bash
dotnet test tooling/Ide/Assimalign.Cohesion.Ide.Database/tests/Assimalign.Cohesion.Ide.Database.Tests.csproj -c Debug
```

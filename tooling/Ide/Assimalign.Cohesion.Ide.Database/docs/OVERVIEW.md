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
| Sql | Open a SQL document, browse tables and views by schema, or select the first 100 rows. The System folder groups virtual views by schema and lists built-in functions and types. |
| Documents | Open an OQL document, browse collections with sampled fields and indexes, or select the first 100 documents. The System folder lists the four catalog collections. |
| Graph | Open a GQL document, browse graph definitions, or inspect values and paths. The System folder runs the seven catalog `SHOW` statements. |
| KeyValue | Scan by prefix, inspect a full value, put or delete a key, and check ETags. |
| Blob | Expand the database to list containers and view their ownership, or open a container by name. Upload several files, list blobs by prefix, and inspect, download or delete a blob. |

**System** is the last, initially collapsed folder for SQL, Documents and Graph, including
databases under **Running locally**. SQL lists the engine's virtual views from an IDE inventory
checked against the real engine and reads column names and types from result headers.
**Select first 100 rows** opens the SQL preview and its results. Graph's **Run** action opens
the GQL statement and its results. **Select first 100 documents** on `COHESION_SCHEMA.FIELDS`
opens an editable query filtered to the first collection because sampling can run across all
collections. Use **Run Query** after choosing a collection. Key-Value and Blob System folders
await new engine catalog calls.

On a Blob container, choose **Upload files...** to open the file picker. In **Browse blobs**,
use **Upload files** to set an optional name prefix and content type before choosing files.
The tool asks once when the batch includes existing names. You can replace all, skip existing
blobs or cancel the batch. The list refreshes after an upload started there.

The editor checks syntax, colors query text and offers keywords in SQL, OQL and GQL.
Colors for built-in functions, aliases and literals work offline. Catalog names gain
colors on the next classification after browsing or IntelliSense loads them.
SQL and OQL suggest system query targets after `INFORMATION_SCHEMA.` or `COHESION_SCHEMA.`
where applicable. Bare `FROM` suggests ordinary objects. The IDE caches system names per
connection on first use and clears them on catalog refresh.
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

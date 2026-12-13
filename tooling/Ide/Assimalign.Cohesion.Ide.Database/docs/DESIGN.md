# Database tool design

## Intent and family map

Each IDE window has its own `DatabaseTool`. The implementation lives in the host so both
shells use identical clients, parsers and value formatting. Only display data and command
arguments cross the IDE boundary. The tool speaks the same Database protocol as an application
running outside the IDE.

The host references the tool and the contract. The tool references the contract and its wire
and language dependencies.

```mermaid
flowchart LR
    Host["IDE host"] --> Contract["IDE contract"]
    Host --> Tool["Database tool"]
    Tool --> Contract
    Tool --> Clients["Database clients"]
    Tool --> Dto["Protocol and type DTOs"]
    Tool --> Languages["Query languages"]
    Tool --> Tcp["TCP connection factory"]
```

| Project | Role |
| --- | --- |
| `Assimalign.Cohesion.Ide.Host` | Owns the tool, routes requests and retains panel rows. |
| `Assimalign.Cohesion.Ide` | Owns `IQueryTool`, the views and the JSON wire shapes. |
| `Assimalign.Cohesion.Ide.Database` | Binds tree actions and editor requests to typed clients. |
| `Assimalign.Cohesion.Database.Client` and the five model clients | Own connection settings, pooling, handshakes and exchanges. |
| `Assimalign.Cohesion.Database.Language` and SQL, Documents and Graph language packages | Supply the shared lexer and local parsers. |
| `Assimalign.Cohesion.Database.Protocol`, `Assimalign.Cohesion.Database.Types`, `Assimalign.Cohesion.Database.Blob.Protocol` and `Assimalign.Cohesion.Database.Graph.Protocol` | Supply diagnostics, field types, blob metadata and graph entities. |
| `Assimalign.Cohesion.Connections.Tcp` | Supplies the TCP driver required by each client. |

The owner approved this L1 tooling dependency on L3 Database packages on 2026-12-12. The
production project has no engine or server dependency. Only tests start servers. The project
references the tooling contract by name, like any other project, because the name resolver
indexes `tooling/` too. No run-time type discovery is necessary. The tool reads fields from `JsonElement`, formats whole
documents with `Utf8JsonWriter` and leaves protocol serialization to the contract's generated
metadata.

## Connections and lifetime

The following object belongs under `settings["cohesion.database"]` in `cohesion/initialize`.

```json
{
  "connections": [
    {
      "name": "Local orders",
      "endpoint": "cohesion-db://localhost:5740",
      "model": "Sql",
      "database": "orders",
      "principal": "anonymous"
    }
  ]
}
```

The settings batch is validated before it becomes visible. A shell may omit settings and
use `database.connection.add` with one such connection object. Names are unique within the
window and compared ordinally after trimming. The model is one of `Sql`, `Documents`, `Graph`,
`KeyValue` or `Blob`. An endpoint can also be a host with an optional port. The default port is
5740. A missing principal means `anonymous`. The host never persists connections.

Node identifiers are opaque to the shell. Database ids incorporate the connection name, model,
endpoint, database and principal. Removing a connection and reusing its name for a different
target cannot redirect a previously opened query document. Catalog node ids include escaped
identifier components, so a slash in a name cannot change its position in the tree.

A short lock protects the connection registry. Each workspace separately serializes complete
scripts, catalog reads and browser actions because a typed connection allows one active exchange.
Other connections can run concurrently. The first wire operation creates one client with one
pooled slot. Holding its open rental across requests preserves explicit transactions between
selections. An unusable rental is disposed before reconnecting on the next operation. Failed
writes are never replayed. A lost connection can lose transaction state.

`database.connection.remove` detaches the workspace, waits for an active operation, then releases
the rental and client. Shutdown completes the change stream and disposes every remaining
workspace. Adding or removing a connection returns the Connections node in `changedNodes`.
Opening a container returns its database node there. These commands send no separate tree
notification. Successful catalog DDL in a query reports the database node through
`WatchChangesAsync`. Phase 2 will use that stream for connection file changes as well.

## Tree and execution

The database node is supplied by the connection settings. SQL's `INFORMATION_SCHEMA.TABLES`
reports both `BASE TABLE` and `VIEW` through `SqlConnection`. One ordered query can populate
either folder and retain schema information. `COHESION_SCHEMA.OBJECT_OWNERSHIP` also includes
other object kinds, so it is unnecessary for this tree. Documents uses `GetCollectionsAsync`.
Preview queries quote each server-provided identifier separately, double embedded quotes and
use `LIMIT 100`. An incoming node id can select a known preview but cannot supply statement text.

`database.query.new` opens a document with the database id and `sql`, `oql` or `gql`. File names
and extensions play no role. Selection offsets form a half-open UTF-16 range. The shared
`TokenLexer` sees the selection as typed, including CR and nested comments. Only GQL enables
left arrows. A semicolon token stays with its statement, and blank segments are ignored.
Trimming adjusts the start position before adding parser and wire offsets. A diagnostic with
no location uses its statement range. Duplicate diagnostic messages collapse within a statement.

Local parsing supplies diagnostics even when a server returns only an error code and text.
The parsed expression also determines which exchange to send.

- SQL uses `QueryAsync` for SELECT, EXPLAIN and mutations with RETURNING. The current client
  preserves the affected count for RETURNING. Other commands use `ExecuteAsync` for the count.
- OQL uses `QueryAsync`. Whole documents retain JSON formatting and named columns distinguish
  a missing field from a null field.
- GQL uses `QueryPathsAsync` for a read-only match returning a single entity or path variable.
  The tool renders labels, properties and relationship direction. Other statements use
  `QueryAsync` for scalar rows and mutation counts.

Each executed statement yields a timed status and any diagnostics. By default, the first failure
marks later statements skipped. `continueOnError` permits further exchanges. Cancellation
propagates to the host. Catalog failures produce a descriptive tree item, while query and browser
failures produce messages. A missing database can surface as `DatabaseNotFound` or a transport
closure during the handshake. The tool preserves the diagnostic the client actually supplied.

Display conversion stops allocating rows at 10,000 per table. Materialized query results and
key scans may already occupy more memory in their clients. Paths and blob lists are drained for
their true counts and clean exchange completion. The host pages the retained rows, reports
truncation and releases them when the shell closes the panel or the host evicts it.

## Browser commands

Each form advertises its command id. The shell sends the original target node, the panel id
and a JSON object keyed by field id. Scans and lists can replace their browser panel. Inspecting
one item opens a separate properties panel.

| Command group | Arguments and outcome |
| --- | --- |
| `database.key.scan` | Optional `prefix`, positive `limit` (default 100) and `encoding` (`text` or `hex`). The range leaves both nullable memory bounds unset. |
| `database.key.get`, `database.key.put`, `database.key.delete` | `key` and `encoding`. Put adds `value` and a condition of `always`, `ifAbsent` or `ifETagMatches`. The last requires `etag`. Delete accepts an optional `etag`. A conditional miss yields a warning. |
| `database.container.open` | `name` adds a session child. Browsing it contacts the server and reveals an unavailable container. |
| `database.blob.list`, `database.blob.properties`, `database.blob.delete` | List accepts an optional `prefix`. Properties and delete use the full blob `name`. |
| `database.blob.upload`, `database.blob.download` | Both take `name` and optional `overwrite` (default false). Upload also accepts `contentType`. |

With no `path` a transfer returns a file picker instruction. The shell keeps the submitted fields
and calls the advertised command again with the chosen absolute local `path`. Uploads stream
from disk. Downloads stream to a newly created temporary file beside the destination. The final
move enforces the overwrite flag after the transfer completes, protecting existing files on
failure or cancellation.

Both transfers report completed bytes through `cohesion/progress` on the command that supplies
the path. Uploads use the local file length as the total and count chunks acknowledged by the
server. Downloads count bytes written to the temporary file and include a total only when the
download stream exposes its length. The current client does not expose it. The command result
confirms that the upload was published or the downloaded file moved into place.

## Extension points and deferred work

A new model needs its client and DTO references, connection factory branch, database action and
wire integration tests. A query model also registers its language, parser and result conversion.
The shared view vocabulary lets a shell render these actions without model-specific controls.

Phase 1 has only manual connections. Phase 2 adds connection files and **Running locally**.
Current clients send a principal without credential evidence. Credentials come with the Visual
Studio and VS Code secret stores in phases 3 and 4 respectively. Phase 5 brings the language
server and additional wire listing verbs, including the support needed to discover databases
and blob containers. Database Studio remains separate until then.

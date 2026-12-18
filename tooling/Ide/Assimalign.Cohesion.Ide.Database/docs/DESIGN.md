# Database tool design

## Intent and family map

Each IDE window has its own `DatabaseTool`. The implementation lives in the host so both
shells use identical clients, parsers and value formatting. Shells send editor snapshots
and commands to the host. The tool speaks the same Database protocol as an application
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
| `Assimalign.Cohesion.Ide` | Owns `IQueryTool`, `ILanguageTool`, the views and the JSON wire shapes. |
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

## Source layout

- `src/` holds the `DatabaseTool.cs` entry point.
- `src/Internal/Workspace/` manages database workspaces, the local database tree, and model icons.
- `src/Internal/Metadata/` reads SQL, Graph and Documents catalog rows and keeps per-connection records keyed by catalog identity.
- `src/Internal/Language/` provides syntax analysis, completion and hover for query documents.
- `src/Internal/Query/` runs queries, splits scripts, and formats result values.
- `src/Internal/Blob/` implements blob browsing and reports transfer progress.
- `src/Internal/KeyValue/` implements key-value browsing and commands.
- `src/Internal/Wire/` manages client sessions and parses command arguments.
- `src/Properties/` holds assembly attributes and error message resources.

## Running locally

The Database tree starts with **Running locally** (`local`), followed by **Connections**.
The first root request runs a scan and starts a two-second timer. Disposal stops the timer
and closes the local workspaces. Construction, configuration and change subscriptions
start no scans. **Refresh** (`database.local.refresh`) scans immediately and returns
`local` in `changedNodes`.

Each [Local Database program](../../../../resources/Database/Assimalign.Cohesion.Database.Hosting/docs/DESIGN.md#development-files)
publishes a [manifest](../../../../assets/schemas/development.manifest.schema.json) and
[database.json](../../../../assets/schemas/development.database.schema.json) in its own
folder under `~/.cohesion/run/`. The tool links Hosting's
[DevelopmentFiles module](../../../../libraries/Hosting/Assimalign.Cohesion.Hosting/shared/DevelopmentFiles)
and Database.Hosting's [DatabaseDevelopmentFiles module](../../../../resources/Database/Assimalign.Cohesion.Database.Hosting/shared/DatabaseDevelopmentFiles)
to share the reader and process checks without loading either hosting assembly.

A scan reads each manifest (up to 64 KiB), checks the PID and UTC start time with a
two-second tolerance and reads `database.json` (up to 1 MiB) only if listed and live.
An inaccessible start time counts as live. The reader skips links and files writable by
the group or others on Unix. Stale, malformed, missing or unsupported files yield no
nodes. The publisher owns cleanup. Unknown properties and formatting changes do not
trigger a redraw. A snapshot contains up to 64 engines with at most 16 endpoints
and 256 databases each. Strings are limited to 512 characters. Application, engine
and database names must contain a non-whitespace character.

Only snapshots with at least one engine appear in the tree. Each program appears
by application name with its PID. Expand it to see engines by name
and model, then their open databases. The first usable `cohesion-db://` endpoint must have
an IP literal or `localhost` and an explicit port. An engine without one is skipped.
Local sessions use the `anonymous` principal. The tool maps `Document` to `Documents`
and `KeyValuePair` to `KeyValue`. `Sql`, `Graph` and `Blob` keep their names.
New models can appear in version 1 files. The tool keeps each nonempty model name and
shows unsupported engines as **Custom engine (not supported)** or, for example,
**TimeSeries engine (not supported)**. An engine with an empty database list shows
**No open databases**.

The program id is `local:<URI-escaped stem>:<UTC start ticks>`. The stem is the folder
name without the `.database` host marker. It retains the PID, sanitized application name
and any sequence suffix, so two applications sharing a process have distinct ids.
The engine and database each append a colon and a URI-escaped name.
Manual ids start with `connection:`, even if a connection
is named after a local node. A rescan preserves a running database's id and reuses its
workspace while the model and endpoint match. Restarting the program changes its id,
so an old query document cannot run against the replacement. Scans and refreshes run
one at a time. The tool skips a database whose workspace cannot be created and adds
each program's nodes to the snapshot together. A change in program membership or
content replaces the snapshot and disposes workspaces that dropped out, and a timer
tick or **Refresh** that detects such a change also sends one `local` notification.
Polling continues on the next tick after a failed scan.

## Manual connections and workspace lifetime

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

Node identifiers are opaque to the shell. Manual database ids incorporate the connection name, model,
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
notification. A query that can change the catalog clears the workspace's cache and reports
the database node through `WatchChangesAsync`, the same stream that reports changes to
**Running locally**. Listing a saved or local database uses connection information already
in the workspace.

## Tree and execution

Local and manual databases share the same workspace actions and catalog queries. The catalog
readers bind columns and JSON fields by name. SQL reads
`INFORMATION_SCHEMA.SCHEMATA` in name order and lists user schemas in the main tree.
Each schema has **Tables**, **Views** and **Sequences**. Database-level **Functions**, **Types**
and **Domains** appear when their SQL-defined rows exist. The Types folder filters for
non-domain rows. Folders show their count beside the label and expand only when they have
children.

Expanding a table loads its columns, keys, checks and indexes in one series of queries
filtered to the table. The reader resolves referenced keys through the constraint and key
column views. When a constraint name identifies multiple tables in the catalog, it shows
details only where those rows agree. Column details show length for character and binary types,
precision and scale for NUMERIC and DECIMAL, and datetime precision for time and timestamp
types when the catalog supplies those values. The column query left joins
`INFORMATION_SCHEMA.COLUMNS` to `INFORMATION_SCHEMA.ELEMENT_TYPES` on catalog, schema,
relation name and `DTD_IDENTIFIER = COLLECTION_TYPE_IDENTIFIER`. One round trip supplies
both scalar and array columns for a table or view. For `ARRAY`, the description and
**Data type** use the element declaration followed by `[]`, including `INTEGER[]`,
`TEXT[]` for unbounded `CHARACTER VARYING`, and modifiers such as `VARCHAR(4)[]`.
The engine currently supports one dimension. Views show their definition in details
and load their columns on expansion. The workspace maps cached records to node properties.
The next fetch of a database's children clears the cache before reading again. Catalog
reads use the same serial session gate as Run Query.

The schema id is `{database}/schema/{escaped schema}`. A relation keeps its id under
`/tables` or `/views` and its **Select first 100 rows** action. Graph groups the results of
`SHOW` under **Labels**, **Relationship types**, **Indexes** and **Constraints**. The
workspace attaches property keys to their definitions by identity. On database expansion,
`SHOW CURRENT GRAPH TYPE` supplies the **Graph type** leaf before the folders when the
database has set a type. Its details show the mode and canonical definition. A label or
relationship type can preview its first 100 matches. SQL and GQL previews double embedded
quotes in each server-provided identifier, and their node ids escape each segment. An
incoming node id selects a registered preview.
A failed catalog read produces **Catalog unavailable** under the requested node.

The tree, panels, commands, uploads and query status lines use `WireSession.Describe`
for client errors. It shows `CODE: message` for the first diagnostic with a nonempty
code, using the exception message if the diagnostic has no text. With multiple
diagnostics, `(+N more)` counts all other entries. Without a coded diagnostic, the
summary shows the protocol code and exception message. SQL and Key-Value include
the client error kind as `Kind/Code` when it differs from the protocol code.

### SQL indexes and types

`SqlCatalogReader` reads `COHESION_SCHEMA.INDEXES` once per table, filtered by `TABLE_SCHEMA`
and `TABLE_NAME`. It groups by `INDEX_NAME` in `ORDINAL_POSITION` order and binds `COLUMN_NAME`,
`IS_UNIQUE`, `IS_PRIMARY_KEY`, `PREDICATE`, `DIRECTION` and `NULL_PLACEMENT`. Each leaf shows
**Kind** and the ownership reported by `COHESION_SCHEMA.OBJECT_OWNERSHIP`.

- For `b-tree`, a null direction means ascending and `DESC` means descending. Details
  supply the default null placement (first for ascending, last for descending). The summary
  omits defaults. `INCLUDE` rows go into **Included columns**. An unfamiliar direction
  stays verbatim in both key displays, with no inferred order or null placement.
- [DIALECT.md, Full-text search](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md#full-text-search)
  specifies `FULLTEXT (<analyzer>)` in `DIRECTION` and a null `NULL_PLACEMENT` for every
  key of an index created with `USING FULLTEXT`. The reader takes the text inside the
  parentheses as **Analyzer**. The leaf shows `full-text` and lists just the key names,
  with a summary such as `(title, body), full-text (english)`. Index leaves have no script action.

Both type queries bind `TYPE_NAME`, `BASE_TYPE` and `ALIASES` from `COHESION_SCHEMA.TYPES`.
For SQL-defined non-domain types, the reader also binds `OWNER` and `OWNING_SCHEMA`.
It reads `DOMAIN_NAME`, `BASE_TYPE` and the same ownership columns from
`COHESION_SCHEMA.DOMAINS`. Types and domains use the same owner properties as tables and views.

If any type has `BASE_TYPE = 'ENUM'`, one query reads `TYPE_NAME` and `LABEL` from
`COHESION_SCHEMA.ENUM_LABELS`, ordered by `TYPE_NAME, POSITION`. Both views return the
stored identifier with SQL quoting already removed. The lookup uses ordinal case-insensitive
type names and preserves label case and whitespace. **Labels** lists SQL string literals
in position order, doubling embedded single quotes. Each enum stays a leaf with a summary
such as `enum (3 labels)`, including a count of zero for an empty enum.

### Graph indexes

`GraphCatalogReader` binds `DATABASE_NAME`, `LABEL_ID`, `LABEL_NAME`, `INDEX_NAME`,
`PROPERTY_KEY`, `IS_UNIQUE`, `INDEX_KIND`, `ELEMENT_KIND`, `ANALYZER`, `DIMENSION` and
`SIMILARITY` from `SHOW INDEXES`. The engine emits one row per owner and property key.
Index names are unique within the database under ordinal comparison. Grouping by that name
produces one record and one leaf at `{database}/indexes/{escaped index name}`. Distinct
owners and keys retain first-seen order, and **Owner IDs** follows the owner names in order.
For `NODE`, the label columns supply **Labels**. For `RELATIONSHIP`, those same columns
identify **Relationship types**. GQL completion and coloring use the definitions and
`SHOW PROPERTY KEYS` independently of these groups.

**Kind** displays `exact`, `text`, `full-text`, `vector` or `point`. **Element** displays
`node` or `relationship`. The summary keeps `Person (name)` for an exact index and
appends the kind otherwise, as in `Movie, Person (title, body), full-text`. Details
show an analyzer for full-text or text indexes when reported, and dimension and similarity
when present.

### System catalog

All five models append one **System** folder after the database's ordinary children.
It starts collapsed. Opening the database performs its usual catalog queries. The System branch
loads its own metadata on expansion and waits for a preview action to run a query for rows.
**Running locally** uses the same workspace and folder as a saved connection.

SQL lists virtual views in name order under **INFORMATION_SCHEMA** and **COHESION_SCHEMA**.
`INFORMATION_SCHEMA.TABLES`, `VIEWS` and `COLUMNS` enumerate stored objects. The IDE keeps the
virtual view names in `SqlCatalogReader`. A test compares the tree with the real engine's
registered views and runs a zero-row query against each listed name over TCP. Expanding a view
loads and caches its result header from `SELECT * ... LIMIT 0`. The header gives names, order
and data types. The wire omits nullability, so the view's columns show **Unknown** for that
property. The view is read-only. **Select first 100 rows** opens a SQL document with the
preview statement and shows its results.

SQL also lists **Built-in functions** and **Built-in types**. Expansion reads the function rows
whose `IS_BUILT_IN` is `YES`, and the type rows whose `IS_SQL_DEFINED` and `IS_DOMAIN` are both
`NO`. The type filter selects the native types and excludes engine-registered domains.
A non-null `ALIASES` value appears in the summary and **Aliases** property. Only the outer
whitespace is trimmed, preserving the engine's list and spelling, for example `INT, INT4`.
Function details use the returned signature, volatility and null behavior where supplied.

The Documents branch lists **COHESION_SCHEMA.COLLECTIONS**, **COHESION_SCHEMA.FIELDS**,
**COHESION_SCHEMA.INDEXES** and **COHESION_SCHEMA.OBJECT_OWNERSHIP**. Each is a leaf with
a description in Details and a **Select first 100 documents** action. A `FIELDS` query can
sample up to 1,000 documents, at depth 16, and return up to 4,096 path-and-kind rows per
collection. An unfiltered query can do that work for every visible collection before applying
`LIMIT`. The `FIELDS` action opens a query with a `WHERE COLLECTION_NAME = ...` filter set to the
first listed collection, or an empty string when the database has no collections. Edit the
filter in the query document, then use **Run Query**. The other three actions run their previews
directly. Expanding the folder performs no sampling.

The Graph branch lists **Labels**, **Relationship types**, **Property keys**, **Indexes**,
**Constraints**, **Current graph type** and **Object ownership**. Each is a leaf with the
corresponding `SHOW` statement in Details. **Run** opens a GQL document and shows the statement's
result table. Expanding the folder uses the statement names already known to the tool.

Expanding a Key-Value database calls `KeyValueConnection.GetKeySpacesAsync`. Each key space
appears under its primary index name, with the index kind and uniqueness beside it. Details
include the database, key space ID and entry space format version. **Browse keys** stays on
the database because a scan accepts key bounds or a prefix and has no key space selector.

Key-Value **System** contains **Functions** followed by **Statistics**. Each database
has one implicit key space. Expanding **System** calls `GetStatisticsAsync` once under
the session gate. The engine reads a fixed record. **Entries** counts live entries and
**Key and value bytes** sums the byte lengths of their keys and values before encoding.
This excludes indexes, previous versions and file overhead. **Approximate size** displays
the same byte count in powers of 1,024 with one decimal place. The description combines
the entry count and size. Counts use invariant grouping.

Expanding **Functions** calls
`GetFunctionsAsync` under the same session gate as key scans. Each registered overload has
its own leaf in server order. The signature uses the SQL function catalog's native type names.
Details include the parameter and return types and whether the body receives null inputs.
An empty registration list yields no children.

The workspace caches successful reads until the database branch refreshes.
If the statistics read fails, **Catalog unavailable** appears beside **Functions**.
If the function list fails, the error appears under **Functions**. **System** remains
available after a failed key space read.

Blob **System** has one leaf, **Container statistics**. Expanding the folder does no wire
work. **Show statistics** drains a fresh `GetContainersAsync` listing, then calls
`GetContainerStatisticsAsync` sequentially for the first 100 names under the session gate.
The separate action and cap bound the number of catalog walks, each of which grows with
the container's blob count. The table follows listing order and excludes names known only
from **Open a container by name**. Each row shows the container, blob count, exact content
bytes, binary size and latest modification time in ISO 8601 UTC. Empty containers have two
zero counts and a blank timestamp. The full count in `TableView.TotalRowCount` lets the host
report truncation.

The panel uses `WireSession.Describe` for listing and statistics failures.
If an `ExecutionFailure` closes the connection during a statistics read, the
container may have been deleted since the listing. The workspace reconnects and
checks a fresh listing. It skips the row and continues with the original names
only if the container has disappeared.

### Documents catalog

Each catalog load reads `COHESION_SCHEMA.COLLECTIONS` and `COHESION_SCHEMA.INDEXES`
once through `DocumentConnection.QueryAsync`. The workspace publishes the catalog only
after both queries succeed. A collection keeps its **Select first 100
documents** action and displays its catalog, owner, owning schema and index count.
It lists **Fields** first, followed by **Indexes**.

Expanding **Fields** reads `COHESION_SCHEMA.FIELDS WHERE COLLECTION_NAME = @name`.
The engine pushes that equality into sampling for one collection. A folder starts
with no count. Its expansion response includes the folder's updated details and
the count of top-level paths. The field sample covers the first 1,000 visible documents
in ordinal ID order, with a maximum depth of 16 and at most 4,096 path-and-kind rows
per collection. Folder details report the sample size and completeness flags. The
path list flag applies within the depth limit. A sample with zero path rows supplies
no size or completeness flags. The folder records that the sample returned no paths
and can be opened again after a write.

The tree groups each rendered path's rows by path and shows its kinds and sampled
document counts. The parent is the longest sampled prefix at an actual path step.
Bare and double-quoted object names use `.` between them. Doubled `""` represents
one quote in a name. Array elements and empty names use the attached steps `[*]`
and `['']`. The reader checks the step count against `FIELD_DEPTH`. A path through an
array can have overlapping counts for different kinds, and a capped path list can
omit kinds. When the rows cannot yield an exact path total, the **Documents** property
reports each returned kind's count.

For **Indexes**, `DocumentsCatalogReader` groups by `COLLECTION_NAME` and binds `INDEX_NAME`,
`PATHS`, `IS_UNIQUE`, `INCLUDE_MISSING` and `INDEX_KIND`. The summary lists paths in key order in parentheses,
then the kind unless it is `BTREE`, then `unique` when set, as in `(title, body), full-text`. Details always show **Kind** and
both flags. A JSON null omits the corresponding setting. Numeric fields use invariant formatting.
An empty **Indexes** folder has no children.

| `INDEX_KIND` | Display | Additional fields |
| --- | --- | --- |
| `BTREE` | `b-tree` | None |
| `FTS` | `full-text` | `ANALYZER` |
| `VECTOR` | `vector` | `DIMENSION` (integer), `SIMILARITY` |
| `PLANAR` | `planar` | `MIN` and `MAX` (doubles), `BITS` (integer) |
| `GEO` | `geo` | None |

The workspace shares a cached catalog and per-collection samples between the tree
and OQL completion. Opening a database branch anew and successful collection or
index DDL clear the catalog, collection names and every field sample. DDL also
reports the database node through `WatchChangesAsync`. OQL INSERT, UPSERT, UPDATE,
DELETE and MERGE invalidate all field samples, including when a lost acknowledgement
leaves the outcome of a write unknown. BEGIN, COMMIT, ROLLBACK and ROLLBACK
TO invalidate samples when the visible snapshot can change. A data invalidation leaves
open branches in place. Reopening a Fields folder or requesting completion uses the
new sample. Both shells use the reloadable branch response to apply updated folder
details at expansion time.

### Blob catalog

Expanding a Blob database under **Running locally** or **Connections** calls
`BlobConnection.GetContainersAsync`. The workspace finishes enumeration under its
session gate before publishing the new targets. Container nodes keep the server's
ordinal name order and use `{database}/containers/{escaped name}`. Each listed node
shows **Owner** (`Adhoc` or `Schema`) and **Owning schema** (`None` for ad hoc
containers). All container nodes support **Browse blobs** and **Upload files...**.

The database keeps **Open a container by name**. The workspace remembers these names
for the host session and appends any absent from the catalog with **Opened by name**
as their description. If a name appears in the catalog, the listed node represents it
with the same id. Re-expansion clears the listing cache and reloads the server's
snapshot, so a dropped container disappears unless it was also opened by name.

If listing fails, the tree shows **Catalog unavailable**, followed by the names
opened manually and then **System**. An interrupted listing publishes no partial results.
A TCP close can reach the client between the workspace's connection check and
the first enumeration step.
The workspace treats the resulting `ObjectDisposedException` as a wire failure only
when the Blob rental is closed.

### Query execution

`database.query.new` opens a document with the database id and `sql`, `oql` or `gql`. File names
and extensions play no role. A nonempty selection forms a half-open UTF-16 range.
Equal offsets describe a caret and execute the full script, just like omitted offsets. The shared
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

Each executed statement yields a timed status followed by its individual diagnostics.
By default, the first failure marks later statements skipped. `continueOnError` permits
further exchanges. Cancellation propagates to the host. Catalog failures produce a
descriptive tree item, while query and browser failures produce messages. A missing
database can surface as `DatabaseNotFound` or a transport closure during the handshake.
The tool preserves the diagnostic the client actually supplied.

Display conversion stops allocating rows at 10,000 per table. Materialized query results and
key scans may already occupy more memory in their clients. Paths and blob lists are drained for
their true counts and clean exchange completion. The host pages the retained rows, reports
truncation and releases them when the shell closes the panel or the host evicts it.

The tool attaches the workspace's tree model icon to query, command and browser
panels. Query tables record the row-major indices of database nulls before formatting
the display strings. Literal `NULL` text and OQL `MISSING` keep their own meaning.

## Editing query documents

`DatabaseTool` implements `ILanguageTool`. Analysis splits the entire snapshot with
`ScriptSplitter` and shares Run Query's parser factory and diagnostic range mapping.
It returns parser errors without executing statements or looking up names. An unbound
document also gets keywords. It needs no database session.

The public `TokenLexer` and each language's `QueryLanguageProfile` handle incomplete
text, quoting, comments and statement boundaries. The vocabulary uses profile keywords
plus contextual SQL SCHEMA, OQL verbs and GQL EXPLAIN. SQL also uses profile function names and
the catalog's SQL-defined functions. Completion scans the rest of the statement for
FROM and JOIN aliases. With multiple sources it requires a qualifier for columns.
Top-level commas in FROM lists introduce another relation. SQL identifiers, including
quoted names, use ordinal case-insensitive comparisons. Column queries and cache keys
use the matched catalog spelling. Graph labels and relationship types remain case-sensitive.
Non-default SQL schemas qualify inserts unless the user has already supplied the
schema. Identifier insertion preserves case and doubles embedded quotes.

SQL and OQL offer system views and collections after their schema qualifier. A bare `FROM`
suggests the ordinary catalog. SQL can complete a system view's columns after its name or alias.
The first System expansion or qualified editor request publishes the system names for that
connection. Column reads are cached by view. SQL reads built-in function and type details on
System expansion. Normal catalog loads perform no extra reads for these names, and refresh
and catalog-changing queries clear them along with the rest of the cache.

`QueryClassifier` runs the same lexer once over a complete snapshot. Frozen sets
index each profile's functions and the shared `StatementTokens` vocabulary so the
lexer can skip linear word searches. A pass over each statement finds aliases,
iteration variables and graph bindings before classifying their uses, including
uses that precede a declaration. The classifier recognizes function calls even
where a name doubles as a keyword. GQL catalog words become keywords after a
statement-leading `SHOW`. Elsewhere, `labels(n)` keeps its function kind.
GQL data patterns can start with `MATCH`, `INSERT` or `MERGE`. A parenthesis directly
after `CREATE` introduces no variable binding, label completion or hover. `CREATE`
remains a keyword for schema statements and `MERGE ... ON CREATE SET`.
Cancellation is checked throughout the scan. Grammar tests compare all three VS Code
keyword and function patterns to the base vocabulary.

Each connection publishes immutable name sets as catalog reads finish. Tables,
views, collections, labels and relationship types map to `type`. A qualified system view or
collection maps to `type` once its name is cached. Columns, sampled
fields and property keys map to `property`. SQL-defined functions supplement
the built-ins. This is a name match within a connection, with syntactic hints
for ambiguous names. Classification reads the published reference without taking
the workspace gate or starting a catalog request. Uncached names stay plain.
A later request sees any names loaded by browsing, completion or hover. Cache
invalidation also clears the affected names.

The tree and the editor share a column cache for tables and views. A first column
request can read just the columns, leaving constraints and indexes for tree expansion.
Table hover lists up to 30 columns with the same summaries used by the tree. Graph
patterns select label or relationship definitions, and a declared variable limits
property keys to its definition. The source is `SHOW PROPERTY KEYS`. OQL uses the
first FROM collection's sample for projections, predicates, grouping and ordering.
A dot following the source alias offers the root fields. A dot following an object
path offers its direct fields. A concrete array index resolves through the sampled
element step. The `[*]` sample notation has no OQL expression syntax. An empty root
property is inserted as an alias-qualified bracket access. After a dot the editor
offers fields that have valid member names. Names compare by exact ordinal spelling
and use OQL identifier quoting on insertion.

Only a holder of the workspace gate loads or invalidates metadata. If the gate is busy
for 1.5 seconds, completion and hover read already published results without using the wire.
Completion includes keywords and marks this list incomplete. Cancellation interrupts
the wait. Refresh and successful catalog-changing statements clear all these entries.

## Browser commands

Each form advertises its command id. The shell sends the original target node, the panel id
and a JSON object keyed by field id. Scans and lists can replace their browser panel. Inspecting
one item opens a separate properties panel.

| Command group | Arguments and outcome |
| --- | --- |
| `database.key.scan` | Optional `prefix`, positive `limit` (default 100) and `encoding` (`text` or `hex`). The range leaves both nullable memory bounds unset. |
| `database.key.get`, `database.key.put`, `database.key.delete` | `key` and `encoding`. Put adds `value` and a condition of `always`, `ifAbsent` or `ifETagMatches`. The last requires `etag`. Delete accepts an optional `etag`. A conditional miss yields a warning. |
| `database.container.open` | `name` remembers a container for the host session and returns the database in `changedNodes`. Re-reading the branch merges the name with the server listing. Browsing an unavailable name reports the server error. |
| `database.blob.list`, `database.blob.properties`, `database.blob.delete` | List accepts an optional `prefix`. Properties and delete use the full blob `name`. |
| `database.blob.uploadFiles` | Accepts optional `prefix` and `contentType`, then `paths` from the picker or a drop and optional `conflict` from the question. |
| `database.blob.download`, `database.blob.upload` | Take `name`, `path` and optional `overwrite` (false by default). The single-file upload command also accepts `contentType` and remains available to callers. |

### BlobBrowser uploads and downloads

**Upload files...** opens a multi-file picker from a container node. VS Code can also run that
action with dropped local files. Both entry points use the file basenames. The **Upload files**
form in a blob list adds an optional name prefix and content type. The tool appends `/` to a
nonempty prefix that lacks it. A blank content type picks the media type by extension or uses
`application/octet-stream`. Before connecting, the tool checks all paths, ordinal blob names
and the 1,000-file limit.

The tool checks each name with `GetPropertiesAsync`. Conflicts produce one modal question
with up to five names and the remaining count. **Skip existing** comes first, followed by
**Replace all**. Dismissing the question ends the batch before any writes.
The shell repeats the command with `conflict=replace` or `conflict=skip`. Each invocation
checks the current names. Replace enables overwrite for every file. Skip leaves out names
found by the check and disables overwrite for the remaining files, so a blob created between
the check and its upload fails the batch. A batch without conflicts starts with overwrite disabled.

The workspace streams one file at a time on its session connection and stops on the first
error or cancellation. Progress counts acknowledged bytes and advances past skipped files
using their selected sizes. The final message gives the acknowledged upload count and, on
success, the uploaded bytes and skipped count. A list-origin command re-reads the container
under the same panel id after completion, failure or cancellation. The browser remembers recent
list filters separately from upload prefixes. After cancellation the read can reconnect and
has its own ten-second deadline. The tree action returns the message alone.

A cancelled or failed upload leaves no **partially visible blob**. The client waits for the
server's publication acknowledgement and discards an incomplete exchange. The server
verifies the transfer length, finalizes the staged stream and commits before acknowledging.
A pre-commit failure aborts the stream and rolls back the owned transaction, preserving any
previous version of the blob. If the acknowledgement is lost after commit, the newly committed
whole blob can be visible even though the client reports cancellation or failure. Earlier
committed files remain visible. See
[BlobConnection.cs, lines 76–88](../../../../resources/Database/Assimalign.Cohesion.Database.Blob.Client/src/BlobConnection.cs#L76-L88),
[lines 329–349](../../../../resources/Database/Assimalign.Cohesion.Database.Blob.Client/src/BlobConnection.cs#L329-L349),
and [BlobDatabaseServerSession.cs, lines 567–598](../../../../resources/Database/Assimalign.Cohesion.Database.Blob/src/Internal/BlobDatabaseServerSession.cs#L567-L598).

With no `path`, the download and the single-file upload commands return a single-file
picker instruction. Downloads stream to a temporary file beside the destination. The final
move enforces overwrite after the transfer completes. Download progress counts bytes written
to the temporary file and includes a total when the stream exposes its length.

## Extension points and deferred work

A new model needs its client and DTO references, connection factory branch, database action and
wire integration tests. A query model also registers its language, parser and result conversion.
The shared view vocabulary lets a shell render these actions without model-specific controls.

Current clients send a principal without credential evidence. The Visual Studio shell reads
connection settings on startup and keeps form additions in the host session. Integration with
IDE secret stores and wire listing to discover databases remain deferred. Database Studio
remains separate.

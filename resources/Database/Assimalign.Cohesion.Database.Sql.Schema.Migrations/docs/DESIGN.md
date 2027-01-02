# SQL schema migrations design

## Family map

The two project references separate document compilation from database access.
The add-on also compiles the `Scripts` module from `Database.Sql.Language`.
This gives it the same statement boundaries as the SQL engine and the Database SDK.

```mermaid
flowchart LR
    Addon["Database.Sql.Schema.Migrations"] --> Sql["Database.Sql"]
    Addon --> Schema["Database.Sql.Schema"]
    Sql --> Language["Database.Sql.Language"]
    Schema --> Language
    Tasks["Sdk.Database.Tasks"] --> Schema
```

| Assembly | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.Database.Sql.Schema.Migrations` | Plan automatic schema changes or authored change sets and supply resumable scripts |
| `Assimalign.Cohesion.Database.Sql.Schema` | Compile canonical documents, classify changes, order operations and generate portable SQL |
| `Assimalign.Cohesion.Database.Sql` | Open databases and run scripts with ordinary checksum, statement receipt and recovery rules |
| `Assimalign.Cohesion.Database.Sql.Language` | Parse SQL, split scripts and render expressions |
| `Assimalign.Cohesion.Sdk.Database.Tasks` | Extract declarations and write the same `PlanForScript` statements with a file header |

The engine references neither schema assembly. Import the add-on namespace for
[builder extensions](OVERVIEW.md#declare-a-database). A weak registration table prevents
duplicate declarations. The add-on has no Hosting or DependencyInjection reference. Its extension container uses
the project root namespace. Only the owning test assembly has internal access.

## Build lifecycle

A weak table keyed by database builder registers one supplier at the first
`Schema`, `Domain` or `AllowDestructiveChanges` call. It takes the finished
`SqlDatabaseSchemaBuilder.Build()` snapshot when the engine builds. The first
callback for a schema reserves its name without case, including the implicit
`dbo` name. A complete `Schema(SqlSchema)` registration excludes all other
declarations on that builder. The engine overload registers the complete value.
The supplier reads the final provisioning mode and uses the borrowed ordinary session for
queries only. The engine disposes the session. Cancellation flows to reads, expansion and
execution. Suppliers see the database before any declared script has run.

The compiler compares the two documents. Catalog queries detect initial name collisions and
conflicting SQL or registered types. On retry the receipt alone selects the committed prefix.
Planning from the live catalog could change script bytes after the first successful ALTER.
Handwritten scripts share schema ownership and can change managed objects. The record
certifies which document was applied, without certifying the current live definitions.

A new non-default schema must be absent, even for an empty declaration. Table
identity includes its schema. Only `dbo.__cohesion_schema` is reserved for
history. Before running a transition that drops a schema the supplier checks
the catalog for objects missing from the recorded document. `CS03204` names
the object that prevents the drop. The planner creates namespaces before use
and drops them with RESTRICT after table drops. Moving a table between schemas
drops its rows and needs explicit destructive opt-in.

The compiler checks column names in CHECK and index predicates before planning.
It also checks key and included columns, full-text storage and analyzer names.
An invalid declaration stops the build before any script runs. Correct it and
build again on the same data. The engine checks predicate volatility and result
types when it binds the SQL. A domain declared both in the document and on the
engine is a name collision (`CS03204`).

The shared renderer writes B-tree key orders, INCLUDE and WHERE clauses and
the analyzer for each full-text index. Changing an index replaces it under
the same name. The planner drops dependent indexes before removing columns.
It rebuilds affected covering and full-text indexes around type changes.
A type change also rebuilds every filtered index on that table.

The supplier cannot check a `CustomType` name that the document does not
declare. An earlier script can still create the type, and no script has run
when the supplier builds the transition. The engine reports an unknown name
with `CS02010` at the statement that uses it. The transition is then
interrupted and accepts only its original declaration. Register the type on
the engine or create it in a script before `Schema`, then build again. The
engine checks conversions during execution too.

The [portable planner](../../Assimalign.Cohesion.Database.Sql.Schema/docs/DESIGN.md#planning-a-forward-only-script)
orders additions and independent checks before dependency removal, TYPE changes and replacements.
Intentional drops run late. A failed rebuild can leave an absent constraint, converted values
or lost data. A data-dependent check can require repair before retry. All work runs inside
Build. Each database is provisioned in order, so earlier commits survive a later failure.
The desired document's destructive opt-in applies in either direction.
It cannot enable operations the planner does not write. Planning refuses
domain redefinition. The add-on never requests a physical reorder. Newly declared columns
append. A position-only change still produces the final history INSERT, leaving
the order seen by `SELECT *` and positional `INSERT` unchanged.

## Record layout

The first script creates this ordinary table. It appears in INFORMATION_SCHEMA, ownership
views and exports. Script ownership protects it from ordinary session DDL. Application DML
can still damage the history.

```sql
CREATE TABLE dbo.__cohesion_schema (
    revision BIGINT NOT NULL, part INT NOT NULL, parts INT NOT NULL,
    digest VARCHAR(64) NOT NULL, payload TEXT NOT NULL,
    PRIMARY KEY (revision, part)
);
```

Revisions start at 1. The lowercase hexadecimal digest covers the canonical v14 UTF-8 bytes.
Each zero-based part carries up to 3,072 bytes as up to 4,096 Base64 characters. A 1 MiB
document occupies 342 rows. The last statement inserts all parts in one transaction using
a VALUES relation cross joined to `SELECT COALESCE(MAX(revision), 0) + 1`. Serialized build
ownership is required for allocating revisions. Retain all revisions. The previous one may
be needed after a crash.

Startup checks the contiguous revision and part sequence and digest of every recorded
transition against its receipt name. It loads the payloads of the newest document and, when
required, its predecessor. It bounds allocation before decoding, checks canonical Base64,
decodes strict UTF-8, validates the format and database name and compares the reserialized
bytes and full digest. A damaged latest record fails startup. No earlier record is substituted.
History metadata and receipt scans grow with the number of deployments.

## Identity and recovery

The name is `cs1.<source-revision>.<source-hash>.<target-hash>`. Hashes are complete,
unpadded Base64URL encodings of SHA-256. Revision zero uses the source token `-`.
The maximum name length is 111 characters. A repeated A to B transition has its own receipt
because its source revision differs. The SQL body uses only the documents, invariant formatting,
LF separators and a final LF. The engine checks its exact UTF-8 SHA-256 on retry.

| State | Apply | Verify |
| --- | --- | --- |
| No record or receipt | Bootstrap and insert revision 1 | Refuse drift |
| Matching record and complete chain | Return no script | Accept |
| Different document and complete chain | Plan from the newest document | Refuse drift |
| Incomplete receipt, source still current | Regenerate the same name and SQL, including bootstrap for revision zero | Refuse |
| Incomplete receipt, target already visible | Regenerate from the preceding document or the empty source and resupply | Refuse |
| Interrupted target differs from declaration | Require the original declaration | Refuse |
| Broken chain, missing record, malformed name or invalid payload | Refuse | Refuse |

An unexplained empty history table is invalid. An interrupted first script can have a receipt
before CREATE TABLE or an empty table after it. DDL and receipt progress commit together.
The final INSERT commits its data receipt before catalog completion. When the target is
already visible, replay lets the engine find the data receipt, skip the INSERT and complete
the catalog prefix. The crash suite exercises both windows for bootstrap and upgrade.

## Capacity and errors

Each transition uses one named script, including the history INSERT. The engine
splits large receipts into [kind-12 catalog records](../../Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#catalog-e4-definitions-and-script-receipts).
The add-on limits the canonical document to 1 MiB and checks that the generated script
can be encoded as UTF-8. SQL still enforces its ordinary statement and object limits.
Receipt chunks and document parts are independent.

Compile refusals use `SqlSchemaMigrationException` with engine, database, available hashes
and structured diagnostics. The original cause and more specific codes survive wrapping.

| Codes | Meaning |
| --- | --- |
| `CS03101`, `CS03103` | Invalid declaration, reserved table or size limit, and Verify drift respectively |
| `CS03105`, `CS03106` | Policy or unsupported operation, and invalid plan respectively |
| `CS03201`, `CS03202` | Inconsistent history or checksum, and interrupted transition respectively |
| `CS03204` | A name collision or an undeclared object that prevents a schema drop |
| `CS02010`, `CS02064` | Unknown type or unavailable built-in assignment |
| `CS03059`, `CS03074`, `CS05057`, `CS05060` | Invalid expression, sequence use, unsupported type or failed canonical round trip |

Parser diagnostics retain their own codes, including `CS00003` for a malformed CHECK
and `CS00007` when the parser exhausts its stack budget. The engine parses the expanded declaration before
execution and enforces its configured memory limits. A small grant can reject the final
statement with `CS05114` even for a document within 1 MiB. The engine executes the
generated statements. If one fails on existing data, `SqlScriptException` names the
script and the one-based statement number. A change log script name includes the
change set ID. The original codes stay in `Diagnostics`. For a constraint violation,
`InnerException` is a `SqlConstraintViolationException` with the constraint name.
Cancellation, storage failures and corruption keep their original exception types.

The add-on uses the schema serializer and a source-generated JSON context for the size check.
The SQL NativeAOT sample exercises explicit registration, script execution and the recorded
digest. There is no reflection-based discovery or dynamic compilation.

## Change log

`ChangeLog` lets the developer choose the order of SQL statements and give each change
set a permanent ID. A data move can add a column, fill it from two others and then drop
the originals. A schema comparison sees only the two endpoints. It cannot place the
UPDATE between the ALTERs. See the [SQL file example](OVERVIEW.md#change-log).

A database chooses one of the two migration suppliers. The first `ChangeLog` call registers the log. Later
calls append to it. A schema declaration also registers a supplier, even when it starts
with `Domain` or `AllowDestructiveChanges`. The second kind of declaration fails at once.
The schema check that would let them coexist is not built yet.

### Build sequence

The supplier reads the script receipts and row headers before the engine runs any
script for this database. It checks the history and plans the work. A current log
returns no scripts. Verify stops here too. It names pending changes with `CS03103`
and reports an interrupted script with `CS03202`.

This is the path through the supplier for one database.

```mermaid
flowchart TD
    Read["Check receipts and row headers"] --> Plan["Plan change sets"]
    Plan --> Pending{"Work pending?"}
    Pending -->|no| Done["Return no scripts"]
    Pending -->|yes| Mode{"Verify?"}
    Mode -->|yes| Refuse["Report pending or interrupted work"]
    Mode -->|no| Render["Render and check script boundaries"]
    Render --> Rehearse["Rehearse the whole log in memory"]
    Rehearse --> Existing{"First log overlaps existing tables?"}
    Existing -->|yes| Stop["Refuse takeover"]
    Existing -->|no| Supply["Return scripts to the engine"]
```

Apply checks every pending script before it returns any. It rehearses the entire
declared log, including completed changes, on an empty in-memory database. The name
and default collation match the real database. The new builder already has the
standard library. The engine catalogs enumerate it first, so copying the remaining
functions, types and casts preserves application overloads.

One `Scripts` callback supplies each change set as a script named by its ID.
The engine reports that ID on failure and numbers statements from the start
of each change set. Rehearsal runs each `RunOnChange()` script twice in a row
at its place in the log. The second script has a unique name. If it fails, the
build names the change set and keeps the engine's error and code. The real
database gets only one run.

The builder disposes a failed or cancelled rehearsal.
The supplier disposes a successful one after reading its tables.
Cancellation flows through both builds.

On a database with no `cl1.` receipt, the supplier refuses `dbo.__cohesion_schema`
up front. It also refuses any table that the rehearsal ends with and the database
already has. Table identity includes the schema and ignores case. Unrelated tables
can coexist. Rehearsal catches errors such as an unknown column before the real
database changes. Existing data can still violate a constraint during Apply.

### Planning rules

IDs compare without case. The newest completed row gives the checksum and outcome.
The first completed run of each change set determines its place in the order.
A rerun does not move it. A `RolledBack` row makes it absent. Its next run counts
as its first.

If a recorded change is missing from the log, compare first runs. If all missing
changes came after the declared ones, the program is older. It can start if it
adds no new change set. Apply and Verify skip reruns while the newer changes
stay in place. An interrupted change still resumes first in Apply.

A first run would turn a missing change into a gap on the next start. Apply and
Verify refuse a gap or a first run that would create one with `CS03201`. The
message names the missing change and the first change that follows it.

| Recorded | In the log | Result |
| --- | --- | --- |
| Interrupted | Same script | Resume first, after the committed prefix |
| Interrupted | Different script or absent | Refuse until the original script finishes |
| Absent | Yes | Run in log order only if the log includes every change still in effect |
| Applied | Same checksum | Skip |
| Applied | Different checksum without `RunOnChange()` | Refuse |
| Applied | Different checksum with `RunOnChange()` | Skip for an older program. Otherwise append a `Reapplied` row in Apply or report drift in Verify |
| Before a declared change in first-run order | No | Refuse the missing change |
| After all declared changes in first-run order | No | Leave it in place. Refuse a requested rollback |

The stored checksum is `1:` followed by the lowercase SHA-256 hex digest of normalized
UTF-8 SQL. Copy token text from the source, preserving case, quotes and literal contents.
Replace each gap of white space or comments between tokens with one space. Touching
tokens stay together. Discard leading and trailing gaps and trailing semicolons.
Changing `a+b` to `a +b` matters. Changing `a +b` to `a/*note*/+b` does not.
The digest contains no token type names or token boundaries. Reclassifying a keyword
or splitting a token into adjacent tokens leaves it unchanged. Author, comment and
rollback SQL are outside the checksum.

### Record and recovery

Script `cl1.log` creates `dbo.__cohesion_changes`. Each execution appends one row.
Its primary key is `position`. The row holds `run`, `id`, `author`, `comment`, `checksum`,
`outcome`, `applied_at`, the original `body` and optional `rollback_body`. The
`schema_digest` column stays null until the schema check is available.

The engine reserves a script receipt before running its first statement. A step
is named `cl1.<run>.apply.<id>`. All new steps in one build share the next run,
one more than the largest in the receipts and rows. An interrupted step keeps
its run, the exact ID spelling in its receipt and its original outcome.

Each script contains the original SQL, LF, a semicolon, LF and one INSERT. The
first LF ends a line comment. The semicolon also terminates a final statement
that omitted it. An open block comment could swallow the INSERT silently.
The shared splitter must find at least one original statement and exactly one
extra statement spanning the INSERT. The INSERT computes `MAX(position) + 1`
with a starting value of 1 and evaluates `CURRENT_TIMESTAMP` in the database.

The engine compares the exact UTF-8 hash of an interrupted script, including its
history INSERT. Even a layout or metadata edit can prevent a resume. The generated
text uses invariant numbers and fixed LF separators. Embedding a clock value,
machine setting or library release would make a retry after a restart or upgrade
unsafe. Leave the text unchanged until the engine completes the receipt.

At startup the supplier reads only position, run, ID, checksum and outcome. Every
completed step receipt needs exactly one row with the same run and ID. Every row
needs a receipt. A malformed name, an unmatched execution or multiple interruptions
stop the build with `CS03201`. Ordinary DML can damage this history.

An incomplete step may already have a row. The INSERT and its data receipt commit
together before the engine advances the catalog receipt. Planning ignores that
row so it can reconstruct the same `Applied` or `Reapplied` INSERT from the preceding
state. On retry the engine sees the data receipt, skips the committed INSERT and
finishes the catalog update.

### Later steps

- **Schema check.** Compare the rehearsed catalog with a declared schema. Record
  its digest so a changed declaration can trigger comparison even on a current log.
- **Takeover.** Find the prefix of the log that produced an existing database.
  Record matching changes as `Adopted` without executing them there.
- **Rollback.** Use stored rollback SQL to undo an omitted suffix newest first.
  Today `AllowRollback()` refuses a build that would undo work. Otherwise it has no effect.
- **Engine support.** Scripts currently reject `BEGIN` and `COMMIT` with `CS03203`
  (#2265). Each statement commits independently. When the engine allows explicit
  transactions, the history INSERT must still follow the developer's transaction.
  A script-created table cannot yet be renamed (`CS03302`, #2507).

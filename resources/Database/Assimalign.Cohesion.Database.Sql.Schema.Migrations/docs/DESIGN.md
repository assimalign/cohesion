# SQL schema migrations design

## Family map

The two direct dependencies separate document compilation from database access.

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
| `Assimalign.Cohesion.Database.Sql.Schema.Migrations` | Register a supplier, check stored state and assemble the transition and final record |
| `Assimalign.Cohesion.Database.Sql.Schema` | Compile canonical documents, classify changes, order operations and generate portable SQL |
| `Assimalign.Cohesion.Database.Sql` | Open databases and run scripts with ordinary checksum, statement receipt and recovery rules |
| `Assimalign.Cohesion.Database.Sql.Language` | Parse SQL and render expressions |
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
statement with `CS05114` even for a document within 1 MiB. Script refusals use
`SqlScriptException`. Constraint violations, cancellation, storage and corruption failures
keep the engine's existing exception identities. The add-on never executes a generated
statement itself.

The add-on uses the schema serializer and a source-generated JSON context for the size check.
The SQL NativeAOT sample exercises explicit registration, script execution and the recorded
digest. There is no reflection-based discovery or dynamic compilation.

# SQL schema migrations design

## Family map

The two project references separate document compilation from database access.
The add-on compiles the `Scripts` module from `Database.Sql.Language` to use
the same statement boundaries as the SQL engine and the Database SDK.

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

## Automatic migration at build

A weak table keyed by database builder registers one supplier at the first
`Schema`, `Domain` or `AllowDestructiveChanges` call. It takes the finished
`SqlDatabaseSchemaBuilder.Build()` snapshot when the engine builds. The first
callback for a schema reserves its name without case, including the implicit
`dbo` name. A complete `Schema(SqlSchema)` registration excludes all other
schema declarations on that builder. The engine overload registers the complete value.
The supplier reads the final provisioning mode and uses the borrowed ordinary session for
queries only. The engine disposes the session. Cancellation flows to reads, expansion and
execution. Suppliers see the database before any declared script has run.

The compiler compares the two documents. Catalog queries detect initial name collisions and
conflicting SQL or registered types. On retry the receipt alone selects the committed prefix.
Planning from the live catalog could change script bytes after the first successful ALTER.
Handwritten scripts share schema ownership and can change managed objects. The record
certifies which document was applied, without certifying the current live definitions.

A new non-default schema must be absent, even for an empty declaration. Table
identity includes its schema. Both `dbo.__cohesion_schema` and `dbo.__cohesion_changes` are reserved for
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

Automatic migration first supplies `cl1.log` if the shared change table is missing.
The first transition creates this ordinary document table. It appears in INFORMATION_SCHEMA, ownership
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
ownership is required for allocating revisions.

A nonempty plan inserts a `Migrated` row in `dbo.__cohesion_changes` just before the
document INSERT. Its ID is `schema:<revision>`. It holds the SQL emitted by the planner,
its checksum and the new document digest. The supplier writes the new revision
number into the ID. SQL assigns the next position and run from the stored maxima.
The text stays the same across retries, even after the change row commits.
A reorder alone gets a revision without a change row.
A missing automatic row does not invalidate a document. Automatic planning never
loads these rows. Retain all revisions. A crash can require the previous one.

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
because its source revision differs. The documents and the source revision determine
the SQL body. It uses invariant formatting, LF separators and a final LF. The engine checks its exact UTF-8 SHA-256 on retry.

| State | Apply | Verify |
| --- | --- | --- |
| No record or receipt | Bootstrap and insert revision 1 | Refuse drift |
| Matching record and complete chain | Return no script | Accept |
| Different document and complete chain | Plan from the newest document | Refuse drift |
| Incomplete receipt, source still current | Regenerate the same name and SQL, including bootstrap for revision zero | Refuse |
| Incomplete receipt, target already visible | Regenerate from the preceding document or the empty source and resupply | Refuse |
| Interrupted target differs from declaration | Require the original declaration | Refuse |
| Broken chain, missing record, malformed name or invalid payload | Refuse | Refuse |

An unexplained empty document table is invalid. An interrupted first script can have a receipt
before CREATE TABLE or an empty table after it. DDL and receipt progress commit together.
The final INSERT commits its data receipt before catalog completion. When the target is
already visible, replay lets the engine find the data receipt, skip the INSERT and complete
the catalog prefix. The same rule applies to the earlier migration row.

## Capacity and errors

Each transition uses one named script, including the history INSERT. The engine
splits large receipts into [kind-12 catalog records](../../Assimalign.Cohesion.Database.Sql/docs/DESIGN.md#catalog-e4-definitions-and-script-receipts).
Automatic migration limits the canonical document to 1 MiB and checks that the generated script
can be encoded as UTF-8. SQL still enforces its ordinary statement and object limits.
Receipt chunks and document parts are independent.

Compile refusals use `SqlSchemaMigrationException` with engine, database, available hashes
and structured diagnostics. The original cause and more specific codes survive wrapping.

| Codes | Meaning |
| --- | --- |
| `CS03101`, `CS03103` | Invalid or mismatched declaration, reserved table or size limit, and Verify drift respectively |
| `CS03105`, `CS03106` | Policy or unsupported operation, and invalid plan respectively |
| `CS03201`, `CS03202` | Inconsistent history or checksum, and interrupted transition respectively |
| `CS03204` | No matching log prefix, a name collision or an undeclared object that prevents a schema drop |
| `CS02010`, `CS02064` | Unknown type or unavailable built-in assignment |
| `CS03059`, `CS03074`, `CS05057`, `CS05060` | Invalid expression, sequence use, unsupported type or failed canonical round trip |

Parser diagnostics retain their own codes, including `CS00003` for a malformed CHECK
and `CS00007` when the parser exhausts its stack budget. The engine parses the expanded declaration before
execution and enforces its configured memory limits. A small grant can reject the final
statement with `CS05114` even for a document within 1 MiB. The engine executes the
generated statements. If one fails on existing data, `SqlScriptException` names the
script and the one-based statement number. An apply script name includes the
change set ID. The original codes stay in `Diagnostics`. For a constraint violation,
`InnerException` is a `SqlConstraintViolationException` with the constraint name.
Cancellation, storage failures and corruption keep their original exception types.

The add-on uses the schema serializer and a source-generated JSON context for the size check.
The SQL NativeAOT sample exercises explicit registration, script execution, the
recorded digest, a declaration check, adoption and rollback. There is no reflection-based discovery or dynamic compilation.

## Change log

`ChangeLog` lets the developer choose the order of SQL statements and give each change
set a permanent ID. A data move can add a column, fill it from two others and then drop
the originals. A schema comparison sees only the two endpoints. It cannot place the
UPDATE between the ALTERs. See the [SQL file example](OVERVIEW.md#change-log).

The first `ChangeLog` call sets the position among scripts. Later calls append to
the same log. A declaration in either order supplies a check. Its supplier returns
no scripts. The log supplies all changes. The destructive option cannot permit or
block log SQL. Its value still contributes to the document hash.

### Build sequence

All suppliers see the database before the first script runs. Verify refuses pending
change sets (`CS03103`) and interrupted changes (`CS03202`). It can rehearse an
unrecorded declaration in memory. It never supplies a script to write a check.

The diagram shows when a build needs a rehearsal and when it can write history.

```mermaid
flowchart TD
    Read["Check receipts and history"] --> Work{"Pending changes?"}
    Work -->|yes| Mode{"Verify?"}
    Mode -->|yes| Refuse["Report pending work"]
    Mode -->|no| Run["Rehearse the whole log"]
    Work -->|no| New{"Unchecked declaration?"}
    New -->|no| Done["Return no scripts"]
    New -->|yes| Run
    Run --> Check["Compare any declaration"]
    Check -->|Verify| Done
    Check -->|Apply| Old{"First log on existing objects?"}
    Old -->|yes| Match["Find the matching prefix"]
    Old -->|no| Supply["Supply scripts in order"]
    Match --> Supply
```

Apply checks the statement boundaries of pending scripts. It runs the entire
declared log as named scripts on an empty in-memory database. The database has the
same name and default collation. The standard library comes first in the engine
catalogs. Copying the remaining functions, types and casts preserves application
overloads. A failure names the change set and its statement. The builder disposes
a failed rehearsal. The supplier disposes a successful one. Cancellation reaches
rehearsal, replay, the catalog queries and the comparison. A rehearsal cannot predict
a constraint violation on existing data.

Rehearsal runs each `RunOnChange()` script twice in a row at its place in the log.
The second script has a unique name. If it fails, the build names the change set
and keeps the engine's error and code. When the change has rollback SQL,
check its statement boundaries with a history INSERT, run the rollback and
apply the change once more before moving to the next change. This catches
both an invalid rollback and a change that cannot run again afterwards.
There is no catalog equality test across a rollback. The author may choose
to keep data or objects. Only the planned executions reach the real database.

### What the declaration checks

Read the log's catalog before creating any other object. Copy the compiled
document under fresh schema and domain names. Map `dbo`, foreign key targets,
qualified column references and uses of declared domains too. Run the statements
from `PlanForScript(null, copy)` through a session in that same database. A column
can use an enum or domain created by the log. A check can call a function from
the log. Read the temporary objects and translate their names back. Both sides
have now passed through the engine. A declaration the engine refuses and a
mismatch both report `CS03101`. A mismatch lists at most ten differences and the
number left out.

Compare both ways. Names ignore case. Expressions retain the spacing and punctuation
shown by the views. Case matters only inside single quotes. Column position and the
two history tables do not count.

| Object | What the check compares |
| --- | --- |
| Schema and table | Name, including the table's schema. Empty named schemas count. |
| Column | Name, storage type, visible length, precision and scale, nullability and literal default, including a negative number. |
| Key or constraint | Name, kind, ordered columns, CHECK expression, referenced table and key columns, update and delete actions. |
| Index | Name, uniqueness, ordered keys, direction and null placement, included columns, predicate and full-text analyzer. An unfiltered unique index appears as a key. |
| Domain named by the declaration | Name and base type as stored. |

Compare constraints by name first. For an unnamed constraint the engine builds
a name from its kind, table, columns and ordinal, or uses `PrimaryKey_<table>`.
Both table and column names can predate a rename. Recognize `PrimaryKey_`
followed by a name. For other kinds, look for the kind, an underscore, at
least one character, another underscore and a decimal ordinal without leading
zeros. The catalog cannot distinguish a developer's `Unique_Email_1` from a
generated name. If the declaration omits that name, look for an unused
constraint on the same table with the same definition. Use each match once.
Report unmatched generated names by definition. Other names must match.

Resolve each foreign key inside its own catalog. The views give the target
schema and key name. Look up the table and ordered key columns. If two tables
in that schema have the same key name in either catalog, compare the schema
and key name. This can happen when an unrelated table reuses a name. The
views cannot tell which of those tables the foreign key references or whether
the reference lists the columns of a key in a different order.

Skip views, functions, enum definitions, sequences and domains the declaration
leaves out. Ignore identity settings, clustering and constraint deferral.
An identity column still has a name, type and nullability. A deferrable foreign
key still has columns and actions.

The builders cannot declare generated, array, geometry or geography columns,
spatial indexes or nonliteral defaults. Ignore such a column or index only
when the declaration omits its name. The same rule covers keys, checks and
indexes that use such columns, including either end of a foreign key, included
columns and predicates. Compare a nonliteral default if the declaration sets
a default. A column with storage type `UNKNOWN` follows the same rule as an
array column. If the target key name is ambiguous, ignore an omitted foreign
key on that basis only when every possible target uses such a column.

For a CHECK or index predicate, read the tokens in the stored expression.
Match bare and quoted identifiers to column names without regard to case.
Skip string literals and function names followed by `(`. A table qualifier
with the same name as an omitted column can also count as a reference.

Neither comparison sees which domain or enum a column uses, its collation,
a function body or a domain's checks, default and nullability. An enum column
appears as `USER-DEFINED`. Neither comparison checks row data.

### Starting a log on an existing database

1. Finish an interrupted automatic transition with its original program first
   (`CS03202`). Leave completed revisions in place.
2. Write the first change set to create what the database already has. Append
   the new work. The whole log must run from empty. During adoption all constraint
   names count, including generated ones. A later change can refer to them.
   Use the existing name, for example `CONSTRAINT PrimaryKey_T_Id_0 PRIMARY KEY (Id)`.
3. If there is no apply receipt and no adopted row, look for database objects.
   Skip the second rehearsal on an empty database. Otherwise run the log again
   through an ordinary session in a fresh database. Read the system views at the
   start and after each change set.
4. Count only names that occur somewhere in that run, including objects dropped
   later. Compare complete table definitions, views, schemas, sequences, enum
   labels in order, domains and all signatures of each SQL function name,
   including volatility and null handling. Include the SQL-only column,
   constraint and index settings above. Ignore column position, script versus
   session ownership, principals and the history tables. Adoption leaves the
   existing objects and their owners in place. Normal DDL restrictions still
   apply. Scripts cannot issue standalone sequence DDL (`CS03074`).
5. Take the first equal point that includes every change named by a completed
   application script. Use the exact spelling because script names are
   case-sensitive. Ignore `cs1.` and `cl1.` receipts for this rule. If
   `people` creates a table and `seed` inserts a row, both points have the
   same structure. Stop after `people` and run `seed`, unless a complete
   script named `seed` proves it already ran. Then include it too.
6. With no match, report `CS03204` before writing. Pick the eligible point with
   the lowest cost, then the most objects in common, then the earliest.
   Count each difference once. A missing object also costs one for each
   member it contains, even though the message lists the object only once.
   Each unrelated object adds the same cost at every point. This lets the
   supplier keep one best snapshot and filter out unrelated objects at the end.
7. Record the matching prefix and apply the rest. On later starts keep declaring
   the log. A schema alone would plan from an obsolete document and fails with
   `CS03105`.

### Planning rules

IDs compare without case. An execution is an `Applied`, `Reapplied` or
`Adopted` row still in effect. The first execution gives a change set its
position in the log. Its latest execution gives its current checksum. A
rerun keeps that first position. Removing the last execution frees the ID.
Its next use starts a new history at a new position, even with different SQL.

Find the earliest execution of any ID missing from this program. A gap
exists only if a change declared **without** `RunOnChange()` first ran
after that point. Both modes refuse a gap with `CS03201`, even with
`AllowRollback()`. A repeatable view must follow the column it reads in
the log. On a fresh installation its first execution follows the column
addition. On an upgraded database the view may have run before the column
existed. Its position cannot tell us which release introduced it.

Without the opt-in, Apply and Verify skip reruns and refuse new change sets
while omitted changes stay in place. A changed checksum without
`RunOnChange()` still fails. With the opt-in, plan the remaining work against
the state left after rollback. In either case, finish an interrupted step
first in Apply.

| Recorded | In the log | Result |
| --- | --- | --- |
| Interrupted apply | Same script | Resume after the committed prefix |
| Interrupted apply | Different script or absent | Refuse until the original script finishes |
| Interrupted rollback | Any log | Resume with the stored SQL in Apply |
| Absent | Yes | Run in log order if no omitted changes remain |
| Applied | Same checksum | Skip |
| Applied | Changed without `RunOnChange()` | Refuse |
| Applied | Changed with `RunOnChange()` | Append a `Reapplied` row or report Verify drift unless leaving newer changes in place |
| Before the first run of a declared change without `RunOnChange()` | No | Refuse the gap |
| No such first run follows it | No | Leave it in place unless rollback is enabled |

A change set's checksum is `1:` followed by the lowercase SHA-256 hex digest of normalized
UTF-8 SQL. Copy token text from the source, preserving case, quotes and literal contents.
Replace each gap of white space or comments between tokens with one space. Touching
tokens stay together. Discard leading and trailing gaps and trailing semicolons.
Changing `a+b` to `a +b` matters. Changing `a +b` to `a/*note*/+b` does not.
The digest contains no token type names or token boundaries. Reclassifying a keyword
or splitting a token into adjacent tokens leaves it unchanged. Author, comment and
rollback SQL are outside the checksum.

### Rolling back

`AllowRollback()` starts at the first omitted execution, or just past the
last execution if the log declares every ID. Move the start back one
execution at a time while the preceding execution is a rerun whose checksum
differs from the declared one and an earlier execution of that ID has the
declared checksum. This includes a view edited just before a release added
a table, or a release that only edited a view. Undo can then restore a
narrower definition that a forward rerun would fail to install.

Stop at the first execution that fails any of these tests. A later release
may deliberately return to an earlier view definition. If a change it
declares first ran after the edit, keep that change and run the view
forward. Without `AllowRollback()`, a return to an earlier checksum follows
the ordinary rules for reruns.

Undo **all** executions from the resulting start, newest first.
Consider a change that adds `Phone` to a table, followed by a rerun of
an existing view that now reads `Phone`.
Dropping the column first would fail. Only the reverse order brings each
step back to the state its SQL left behind. On a fresh installation the
view ran only once, so undo drops it using stored rollback SQL and the
older release then applies its definition as a first run.

Follow each ID's chain of executions, merging the chains by descending
position. Combine adjacent executions of the same ID into one step. If
another change intervenes, return to the intermediate definition before
undoing that change. A step that leaves an earlier execution restores its
body and checksum and keeps the first position. Otherwise it runs the newest
non-null rollback SQL stored by the executions still in effect. A comment
alone explicitly permits an empty rollback. The older program's code cannot
supply or replace this SQL.

Before running anything, refuse a missing rollback for any ID that would
disappear (`CS03105`, up to ten names). If the log omits a change, an
incomplete apply blocks rollback (`CS03202`) until the program that declares
it finishes the change. If the log declares every ID, Apply resumes even
with `AllowRollback()`. The resumed execution is the newest and matches
the log, so the walk back stops there. Verify refuses interrupted work. With
work pending it lists the steps to undo in order and then the changes to run
(`CS03103`). Apply follows the undo steps with ordinary reruns and first
runs in declaration order. This permits an older release to add a hotfix
after removing the newer changes.

#### Replay in execution order

A rehearsal from the current declarations can miss an error. A new middle
change runs after the recorded changes on the real database. An edited view
can be valid on an empty database but lose a column from its earlier version.
Discovering this after a receipt starts can block every release.

Before supplying new rollback steps, rebuild a fresh in-memory database with
the same settings as rehearsal. Run the `body` of every `Applied`, `Reapplied`,
`Adopted` and `RolledBack` row as a script in position order. Exclude automatic
migrations and checks. Then try the planned SQL in its real order. Also do
this for ordinary work with history if a change reruns or a new change
precedes a recorded one in the log. Appending only at the end needs just
the usual rehearsal.

Try restoring the previous text by itself first. A dependent view can
prevent dropping a view or SQL function (`CS03302`). If replacement fails,
for example because `CREATE OR REPLACE VIEW` cannot remove a column
(`CS03033`), retry with the stored rollback SQL followed by the previous
text when both exist. Start again on a fresh database because some
statements may have committed. A receipt fixes that choice on resume.
Restoring the earlier text alone leaves objects created only by the newer
text, so if a later step conflicts with one, replay refuses the rollback
before the database changes.

A failed step names the change set and retains the engine diagnostic.
For example, a narrower view that cannot replace the recorded one now
fails before any real write. If the history itself cannot be replayed,
report that failure before a new rollback. Without a new rollback, keep
the ordinary rehearsal result. An application may have retired a function
that earlier SQL called.

#### Checking stored SQL

Ordinary DML can change history. Running its SQL as a provisioning script
would let a writer drop tables. For each execution that supplies rollback
SQL or a previous body, reconstruct its exact original `apply` script.
For an adopted execution reconstruct the entire `adopt` INSERT, including
all its rows in their original order. Supply each original once ahead of
the rollback scripts. Use the exact receipt spelling. A case change in a
name could otherwise start a fresh script.

The engine checks every supplied script's UTF-8 hash, statement count and
recorded targets before running even an earlier static script. A different
body fails with `CS03201`. The engine skips completed originals even if
objects have since changed or disappeared. The normalized checksum alone
cannot protect this path because a writer can edit that column too and
the checksum excludes rollback SQL. In-memory replay happens inside the
supplier before receipt validation. Application functions must be safe to
run there without external effects, even when called by edited history.

### Record and recovery

Script `cl1.log` creates `dbo.__cohesion_changes`. Each change set gets a row.
Its primary key is `position`. The row holds `run`, `id`, `author`, `comment`, `checksum`,
`outcome`, `applied_at`, the original `body` and optional `rollback_body`. The
`schema_digest` column holds the document hash for `Checked` and `Migrated`.
A check has ID `schema` and a null body. Its `checksum` identifies the whole log.
For each change set in declaration order, write its ID in invariant uppercase,
LF, its versioned SQL checksum and LF. Hash the combined UTF-8 bytes once with
SHA-256. Use the same `1:` prefix and lowercase hex. Author, comment, rollback
SQL and `RunOnChange()` do not count. A check missing either hash is invalid.

The engine reserves a script receipt before running its first statement. A step
is named `cl1.<run>.apply.<id>`. All new steps in one build share the next run,
one more than the largest in the receipts and rows. An interrupted step keeps
its run, the exact ID spelling in its receipt and its original outcome.

Each apply script contains the original SQL, LF, a semicolon, LF and one INSERT. The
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

Each rollback script uses the same separator and INSERT as an apply. Its
position in the name is the **earliest** execution removed by that step.
One run can undo the same ID more than once.

- `cl1.<run>.revert.<position>.<id>` runs the previous body alone.
- `cl1.<run>.undo.<position>.<id>` runs the rollback SQL. For a rerun it
  appends LF, a semicolon, LF and the previous body.

The INSERT records the next position, run, ID, `RolledBack`, the exact
combined body and its checksum. Author, comment and rollback SQL are null.
A comment-only rollback can have just the INSERT. The full script name must
fit the engine's 128 characters, including both numbers and the ID.

Read rows by position. Match each `RolledBack` row to the unmatched undo or
revert receipt of its run and ID with the highest position. Remove that ID's
executions from the named position onward. Each completed apply, rollback or
check receipt needs one row. A complete adoption needs the count in its name.
Each log row needs a receipt. A malformed name, an unmatched execution or
multiple interrupted apply or rollback steps stop the build with `CS03201`.
Automatic rows contribute only to the highest run.

`cl1.<run>.adopt.<count>` precedes any pending steps. One INSERT writes all
`Adopted` rows, with original bodies, rollback SQL, checksums and metadata.
Partial adoption would cause a restart to execute changes already present.
After a stop before commit, decide again under the next run. Once the rows
exist they count even with an incomplete receipt.

`cl1.<run>.check.<document hash>` is the last script supplied by the log.
Its single INSERT records that this log produced a schema matching this document.
Keep both hashes out of apply scripts so an interrupted change can finish with
a revised declaration or a longer log.

Pending work always triggers rehearsal. With no pending work, skip rehearsal if
there is no declaration or any complete check matches both the log checksum and
the document hash. Each rehearsal starts with an empty database, so later runs
cannot change that result. An incomplete check never counts or resumes. Apply
uses the next run for a new check. Verify accepts a match without recording it.

An incomplete step may already have a row. The INSERT and its data receipt commit
together before the engine advances the catalog receipt. Planning ignores that
row so it can reconstruct the same `Applied`, `Reapplied` or `RolledBack` INSERT
from the preceding state. On retry the engine sees the data receipt, skips the committed INSERT and
finishes the catalog update.

After an interrupted rollback, any program with a log must finish that step
in Apply mode, even without `AllowRollback()`. The intermediate state fits
neither release. The supplier reconstructs the step from its name and stored
sources, then plans as though it finished. A newer program can reapply the
removed change. An older program can leave the remaining suffix or continue
undoing it. Verify refuses the interruption with `CS03202`. Replay cannot
predict failures on live rows. Supply a data repair with `Script(...)` before
`ChangeLog` to let the interrupted step finish.

### Later steps

- **Engine support.** Scripts currently reject `BEGIN` and `COMMIT` with `CS03203`
  (#2265). Each statement commits independently. When the engine allows explicit
  transactions, the history INSERT must still follow the developer's transaction.
  A script-created table cannot yet be renamed (`CS03302`, #2507).

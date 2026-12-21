# Database SDK Design

## Directed index migrations and compiled v13 (#1631, SQ-K1; #1787, SQ-K4)

CompiledSchemaIndex.KeyOrders reaches migration SQL for initial indexes and drop/add replacements,
including partial indexes. The writer emits DESC, ASC's NULLS LAST and DESC's NULLS FIRST;
it omits ASC and each direction's default NULL placement (ASC NULLS FIRST, DESC NULLS LAST).
Runtime and SDK render the same key order clauses. Zero-filled and omitted key vectors share the ascending
default. A rendered v13 schema plans no operations against the resulting catalog, including
primary keys, UNIQUE indexes, plain/DESC defaults and explicit FIRST/LAST overrides.
Key-order changes participate in the shared migration planner's equality test. SDK artifacts and
baselines use v13 and reject v12 and earlier documents before writing a migration or creating
its directory. All input and SQL-fragment validation finishes before directory creation; malformed
DEFAULT and predicate tests assert that no output directory exists. Compilation uses the shared
CurrentFormat, so regenerated artifacts use v13. The source
extractor's existing single-member Index declaration stays ascending; directed composite keys
are expressed by the shared compiled metadata. No project reference or public seam is added.


## Compiled SQL schema v10 (#1630, SQ-P1)

The shared compiled index record added optional Predicate text in v10. SDK artifacts and baselines
used v10 and rejected v9 and earlier formats through the existing gate. SDK extraction keeps its
unconditional typed Index declarations; no extractor API or project boundary changes.

The migration writer retains predicates on initial indexes and drop/add replacements. It parses
the fragment both directly and inside parentheses, verifies the fixed SELECT carrier, and emits
only the canonical expression AST. Identifier and string escaping therefore follow Sql.Language;
trailing statements, clauses and comments cannot escape into the generated migration. Partial
UNIQUE indexes retain their subset and NULL-distinct semantics when the script executes.


## Compiled SQL schema format v9 (#1723, SQ-F1)

The runtime contract adds CompiledSchemaConstraint.OnUpdate and advances v8 -> v9. SDK extraction
uses the same compiled records, so an ordinary typed References declaration serializes NO ACTION
update metadata with the runtime's identical document/hash. The builder signature is unchanged.
The shared compiled record preserves explicit update actions; engine migration rendering emits them.
SDK migration scaffolding retains its existing constraint-operation refusal. Earlier artifacts, including v8,
are refused by the shared format gate before creating a migration; rebuild artifacts and recreate
affected databases. This change updates the SDK's format pins and parity tests only.

## SQL type aliases (#1108)

All three national names accept optional VARYING: NATIONAL CHAR VARYING, NATIONAL CHARACTER
VARYING and NCHAR VARYING resolve to unpadded String, like VARCHAR. Without VARYING they
resolve to padded Character, like CHAR; bare padded names default to length one, while
bare varying names are unbounded. This follows PostgreSQL src/backend/parser/gram.y:15130-15140.

The shared SqlTypeModifiers source admits ISO multi-word names and SQL Server lexical aliases
in extracted typed column declarations. VARCHAR(MAX), NVARCHAR(MAX) and VARBINARY(MAX) are
unbounded; NCHAR, NATIONAL CHAR and NATIONAL CHARACTER normalize to padded Character like CHAR. Temporal
precision, 7 included, stays COHDBSDK106 with CK00001 detail. The canonical format advanced
v6 -> v7 in runtime and SDK together because NCHAR CustomType now normalizes to Character
rather than remaining an unresolved domain name. Earlier artifacts and migration baselines
are refused without an upgrade path. Migration SQL retains the validated CustomType spelling.

## Fixed-length strings (#1437)

SDK and runtime advanced to **cohesion/database-schema/v6** together in #1437. CLR char maps to Character (19)
with length one, and explicit CHAR(n)/CHARACTER(n) string columns normalize through the schema
snapshot to Character with length n. Shared SqlTypeModifiers still owns length validation.
Migration SQL renders CHAR(n), and switching between CHAR and VARCHAR is an AlterColumn change.
The runtime/SDK parity test includes a fixed-length key alongside domains. Earlier artifacts and
baselines (v5 included) fail the format gate; rebuild them and recreate affected databases.

## Boundaries

SQL namespaces (#1030) do not change typed-schema targeting. Migration SQL still qualifies
tables with dbo, now read from shared SqlNamespaceNames.Default, the same stateless rule used
by runtime provisioning. CREATE SCHEMA is SQL-only; builders expose no namespace target.

A database's C# schema declaration is the only schema source. The SDK compiler reads Roslyn
syntax and symbols from `@(Compile)` and `@(ReferencePath)`; it never invokes `Program.Main`,
starts an engine, loads a consumer plug-in, or scans `Schema/**/*.sql`. The compiler lowers each
declaration into the SQL family's `SqlCompiledSchema` contract and uses the schema's own canonical
document and hash, so build, migration and provisioning artifacts share one contract.

Owner decision 59 (2026-10-09) specifies per-database artifacts and the inline schema anchor.
The SDK accepts one declaration per database through either anchor below.

| Anchor | The database it declares |
| --- | --- |
| `SqlDatabaseBuilder.Schema(Action<SqlSchemaBuilder> declare)` | The constant first argument of the `SqlDatabaseEngineBuilder.AddDatabase(name, configure)` whose callback parameter receives the call. |
| `SqlSchema.Create(name, configure)` or `SqlSchema.Compile(name, configure)` | Its constant `name`. A `SqlSchema` value reaches an engine through `AddDatabase(SqlSchema)` or `database.Schema(SqlSchema)`, neither of which is a second anchor. |

The extractor resolves both the engine instance members and the extension blocks in
`Assimalign.Cohesion.Database.Sql.Schema.Migrations.SqlSchemaExtensions`. For a block member
Roslyn supplies the receiver type through the extension parameter. For an explicit static call
such as `SqlSchemaExtensions.Schema(database, declare)`, the first method parameter carries
the receiver. In both cases the receiver must be the database parameter of the enclosing
`AddDatabase` callback. Passing an existing schema value to either builder uses its original
factory as the single declaration, even when the factory call is nested in the registration.

`CSharpSchemaExtractor` checks the declaring assembly and type of each registration, then
reads calls on `SqlSchemaBuilder`, `SqlTableBuilder<TRow>`, `SqlTypeBuilder` and
`SqlPrincipalBuilder` from the consumer's compilation. The task references
`Database.Sql.Schema` and `Database.Sql.Language`. The engine and migrations assemblies
are consumer metadata. Tests use both assemblies and additionally bind the real extension
metadata against a minimal builder surface to exercise block syntax while the instance
members take precedence.

The C# function, trigger and extension declarations, their extraction and the expression
canonicalizer that turned their lambdas into canonical C# text are gone (owner decision 57 of
2026-10-09): nothing ever executed them. Engine functions are registered on the SQL engine
builder, and SQL-defined functions arrive through DDL.

The SDK is a build-time layer. Its tasks may run under the JIT-based MSBuild host and reference
the AOT-compatible `Database.Sql.Schema` package, but the task and Roslyn assemblies never enter the
consumer's runtime closure. The task references `Database.Sql.Schema` and `Database.Sql.Language`
(per the `COHLIB001` same-area rule). Migration DEFAULT validation uses the public SQL parser and
expression renderer, avoiding a second literal grammar; it does not pull the SQL engine, its storage implementation, or
`Connections.Tcp` into MSBuild. With #1113's named/derived FROM variant, the DEFAULT
carrier check explicitly requires `SqlTableReference`; a derived relation cannot
be substituted for the fixed carrier. No reference or schema-artifact format changes.

## Model selection

`CohesionDatabaseModel` is an exact selector. The shared targets file contains explicit,
allowlisted imports:

- `Sql` imports `Sdk.Database.Sql.targets`.
- `KeyValuePair` imports `Sdk.Database.KeyValuePair.targets`.

Each imported file sets `_CohesionDatabaseModelTargetsLoaded` and registers one private compile
target through `_CohesionDatabaseModelCompileTarget`. An absent selector fails with
`COHDBSDK001`; an incomplete model file fails with `COHDBSDK002`. Explicit imports are deliberate:
a project property can never expand into an arbitrary import path.

## Build contract

`CohesionDatabaseCompileSchema` runs after references resolve and before `CoreCompile` when
`CohesionDatabaseProject=true`. Model targets pass the same C# inputs to
`CompileDatabaseSchemaTask` with their fixed model identity. SQL supplies the compiled-schema
contract; KeyValuePair compilation fails with `COHDBSDK106` until that model owns a schema
package. The diagram shows the path from the C# to the artifacts and a migration.

```mermaid
flowchart TD
    Source["Program.cs: AddDatabase(name, database => database.Schema(...)) or SqlSchema.Create(name, ...)"]
    Extract["CSharpSchemaExtractor: one declaration per database"]
    Write["CompiledSchemaSourceWriter: SqlCompiledSchema per database"]
    Artifacts["cohesion/database/name.schema.json and name.schema.sha256"]
    Migration["CohesionDatabaseCreateMigration, CohesionDatabaseName=name"]
    Folder["Migrations/name/NNNN_migration.sql and .schema.json"]
    Source --> Extract
    Extract --> Write
    Write --> Artifacts
    Artifacts --> Migration
    Migration --> Folder
```

The task accepts only statically analyzable schema declarations: names and numeric configuration
are compile-time constants, selectors are direct members, schema callbacks are inline lambdas,
and a `database.Schema(...)` call is made on the `AddDatabase` callback's own parameter (a helper
method that receives the `SqlDatabaseBuilder` works at run time but fails here; declare a reusable
schema as a `SqlSchema.Create(name, ...)` value instead). Artifacts are keyed by database name
alone, so a database name is unique across every engine of the project, although two engines may
each own a database of one name at run time. A schema principal fails the build
(`COHDBSDK108`): every SQL engine build refuses it before touching a file (`CS03101`, owner
decision 58), so an artifact for it would only move the failure to the first start. Every
declaration is compiled before any artifact is written, so a failure replaces none.

Every table selector strips parentheses, casts, and `checked`/`unchecked` expression contexts in
any nesting order before resolving the direct row member. This applies uniformly to columns,
primary keys (`Key` and `PrimaryKey`), indexes, foreign keys, `Default`, and `DefaultSql`, matching
the runtime's `Convert`/`ConvertChecked` expression-tree handling. The selected member's declared
type remains the storage type: `Default<short>(row => checked((short)row.Number), (short)7)` on an
`int` member stores literal `7` on an Int32 column. Runtime/SDK canonical document and hash parity
cover these wrappers across every selector operation.

`table.Check(name, sql)` extracts as two compile-time string constants into
a CHECK constraint with the text as written and no columns, the record the runtime compiler
writes, so the artifact's document and hash equal the runtime's (`CompileDatabaseSchemaTaskTests`).
The schema extraction task does not parse CHECK SQL, and
**native functions are invisible to it**. A CHECK that calls a function the application registers
on its engine builder compiles into the artifact like any other; the engine's build binds it to its
function catalog before it touches a file (`CS03101` when it does not bind). A CHECK's name
shares the table's constraint, primary-key and index name space (`COHDBSDK105`, as the runtime
compiler's `DuplicateDeclaration`).

`table.Column(selector, sqlType)` and `schema.Type<T>` extract with the same
parity. The SQL type is a compile-time string constant kept as written (`COHDBSDK104` when it is
not one), checked for the runtime's identifier/Int32 argument shape and shared modifier
ranges (`COHDBSDK106`), and a member declared with two names is `COHDBSDK105`. **Domains are
invisible to the task** as functions are: a column of a domain the application registers on its
engine builder compiles into the artifact, and the engine's build resolves the name before it
touches a file. `schema.Type<T>(t => t.Decimal(p, s))` is a domain named for `T`'s simple name, as
the runtime compiler names it; a generic or array `T`, which has no such name, is `COHDBSDK106`.
`table.Default<TValue>(selector, value)` accepts C# compile-time constants: strings, characters,
Boolean values, numeric values, `null`, and enum members (including constant expressions and
casts). Roslyn evaluates the expression and the extractor applies its contextual numeric
conversion, so `Default(row => row.Amount, 7)` on a decimal member produces exactly the literal
the runtime builder receives. Both paths compile the same stateless internal literal renderer
from `Database.Sql.Schema/shared` through `CohesionSharedSource`; no public helper or
shipped-to-shipped internal grant widens that boundary. The renderer quotes strings and doubles
apostrophes, preserves decimal scale using invariant culture, writes uppercase Boolean and NULL
literals, and validates the value against the member's mapped storage type. Characters use string
storage; enums use their underlying integer's storage, widening unsigned enum storage where
necessary. Explicit SQL type names still resolve and validate at engine build.

A value Roslyn cannot evaluate fails with `COHDBSDK109`, at its source location, naming
`DefaultSql` as the escape hatch. The extractor does not invoke constructors, read mutable fields,
or execute helper methods. Date/time, Guid, and binary CLR values are supported by the runtime
builder; their nonconstant C# constructions use `DefaultSql` in SDK-analyzed declarations.
`table.DefaultSql(selector, sqlLiteral)` retains the existing requirement for a non-empty
compile-time string constant (`COHDBSDK104`) and preserves its SQL text for engine validation as
exactly one supported literal before any file is touched. Typed mismatches are `COHDBSDK106`.

Either verb selects a column on its own, before or after `Column`, including an explicit SQL
type or inferred domain. Repeating the same rendered literal is idempotent; a different literal
for that column is `COHDBSDK105`. Only `DefaultLiteral` reaches the document: a typed default and
`DefaultSql` containing its exact rendered literal produce identical documents and hashes. The
shape retains the B2 members; #1438 advanced the format to v5 for decimal normalization. The SDK/runtime parity tests cover every constant kind, all enum backing widths,
nullable values, implicit numeric conversions, constant concatenation, named arguments, domains,
and exact document/hash equality. Foreign-key compatibility compares the compiled storage and
SQL type metadata, so an enum and its integer storage, or char and string, match when their
domain/type declarations do too.

The diagnostics:

| Code | Meaning |
| --- | --- |
| `COHDBSDK100` | A source or reference could not be read, or the language version is unknown. |
| `COHDBSDK101` | No schema declaration was found, or a database name (compared ignoring case, across every engine of the project) has more than one. |
| `COHDBSDK102` | A name is not a non-empty constant (a CHECK's included); a `database.Schema(...)` call has no constant enclosing `AddDatabase` name; or a database name cannot name a file. |
| `COHDBSDK103` | A schema, table, type or principal callback is not an inline lambda. |
| `COHDBSDK104` | An operation the DSL does not support, or a CHECK's SQL text, column's SQL type, or DefaultSql literal that is not a non-empty constant. |
| `COHDBSDK105` | A duplicate table, type, principal, column, index or primary key, a conflicting column type or DEFAULT literal, or a CHECK named as another of its table's constraints, its primary key or one of its indexes. |
| `COHDBSDK106` | Invalid type modifiers naming the table/column or domain; or a semantic error: a dangling or mistyped reference, a column whose CLR type is not a SQL column type (the message lists the supported types), the KeyValuePair model, or a compiled-schema validation error (prefixed with the database name). |
| `COHDBSDK108` | `SqlSchemaBuilder.Principal`: a declaration every SQL engine build refuses (`CS03101`) until principal and grant DDL exists. (`SqlSchemaBuilder.Type<T>` was refused here too until E3 made it a domain.) |
| `COHDBSDK109` | A typed Default value is not a C# compile-time constant; use DefaultSql with a constant SQL literal. |

The outputs are:

| Name | Default | Meaning |
| --- | --- | --- |
| `CohesionDatabaseSchemaOutputDirectory` | `$(IntermediateOutputPath)cohesion/database/` | Holds `<database>.schema.json`, the canonical `SqlCompiledSchema` JSON, and `<database>.schema.sha256`, the lowercase SHA-256 of its exact UTF-8 bytes, for every declared database. |
| `schemas.manifest` | In the output directory | The databases whose artifacts the task wrote, one name per line. |
| `CohesionDatabaseSchema` items | Set by `CohesionDatabaseCompileSchema` | One per database the manifest lists (its schema document, full path), with `DatabaseName` and `HashPath` metadata, for downstream targets. |
| `Schemas` task output | `CompileDatabaseSchemaTask` | One item per database, named for it, with `Hash`, `SchemaPath` and `HashPath` metadata. |

The document format is `cohesion/database-schema/v13`, shared with the runtime compiler and the
migration baseline writer. B2 introduced `defaultLiteral` in v4; #1438 advanced to v5 because
decimal scale normalization changes a raw v4 NUMERIC(p) document's identity. #1437 advanced
to v6 for Character identity, and #1108 to v7 for NCHAR normalization. #1422 advances to v8:
TimeSpan defaults render as exact signed seconds instead of CLR day-dot-clock text, changing
the canonical document and hash for the same declaration. Earlier formats, including v7, are
refused before normalization. Rebuild artifacts and recreate
databases recording an earlier schema format; no old hash or identity is reconciled. Reading an
old artifact or migration baseline reports COHDBSDK206 with the schema.format refusal and remedy,
without writing a migration. Runtime deserialization uses SqlSchemaValidationException with
InvalidDocument. The document contains semantic data only, never source paths or timestamps. The task writes with
LF line endings and avoids replacing unchanged outputs. The manifest is the only record of which
files in the directory are the SDK's: the task deletes the `.schema.json` and `.schema.sha256`
files of a database its previous manifest listed and that is no longer declared, and leaves every
other file alone, so a consumer's own `*.schema.json` in an overridden directory is neither deleted
nor read as a database. The manifest is written on every successful compile and is the model
target's incremental output. Editing C# or a reference assembly, deleting the directory, or
pointing `CohesionDatabaseSchemaOutputDirectory` somewhere new invalidates it; and
`_CohesionDatabaseCheckSchemaArtifacts`, which runs before the model target, deletes the manifest
when an artifact it lists is gone, so a hand-deleted artifact is written again instead of the build
reading a partial set. The artifacts and the manifest are `FileWrites`, and `Clean` removes them.

## Migrations

`CohesionDatabaseCreateMigration` first compiles the desired schemas, then works on one database,
named by `CohesionDatabaseName` (compared ignoring case), which a project that declares exactly one
database may omit. Without it in a project that declares more, the target fails with
`COHDBSDK207`, and with a name the manifest does not list with `COHDBSDK203`; both list the
declared databases. Each database numbers its own migrations in `$(CohesionDatabaseMigrationsRoot)/<database>/`
(default `Migrations/<database>/`), so two databases never share an ordinal sequence or a file
name. The folder is found by its name ignoring case, as database names compare, so a declaration
renamed only in case (`Sales` to `sales`) keeps its history on a case-sensitive file system too
(#1392); a new folder takes the declared spelling, and two folders that match one database fail
the target with `COHDBSDK208`. A required, sanitized `CohesionDatabaseMigrationName` is combined with the next four-digit
ordinal. SQL compares the new document with the database's newest `NNNN_name.schema.json`
baseline through the shared `SqlSchemaMigrationPlanner`, renders operations in planner order, and
atomically emits matching `NNNN_name.sql` and `NNNN_name.schema.json` files. There are no
timestamps. Missing names, invalid schemas, unsupported/destructive operations, and path
collisions fail without partial outputs. `KeyValuePair` fails explicitly because a SQL script is
not a valid migration artifact for that model. SQL text uses the same guarded, `dbo`-qualified
dialect as the runtime renderer; the writer explicitly rejects constraint operations,
ALTER TABLE metadata, and required column additions that have no non-null literal default or backfill.
Every emitted column retains its DEFAULT. The literal carrier guard follows
SqlSelectExpression.From's join-tree list (#1109): exactly one unaliased carrier table,
with no joins or comma siblings. No new engine reference or visibility grant is needed. The migration writer validates it as exactly one SQL
literal through `Sql.Language`, then renders the parsed value, accepting a minus sign on a numeric literal and no other expressions, so signs, Boolean spelling and
escaped strings match the runtime's DDL. Required additions retain the shared planner's
conservative destructive-change opt-in; after that opt-in, a non-null default makes the DDL valid;
`DEFAULT NULL` has the same effect as absence and cannot supply that addition. Nonliteral text is
`COHDBSDK206` before either the SQL script or the new baseline is written. Engine-specific domain
resolution and default value conversion remain runtime validation, as the SDK does not build an
engine. SDK tests compare scripts for the same plans directly with `SqlMigrationScriptGenerator`.

### ALTER COLUMN files (#1756)

The writer and SqlMigrationScriptGenerator compile Sql.Schema's stateless
`shared/MigrationLowering` module. It owns ALTER COLUMN statement text, phase order, rewrite
classification and payload/type refusals. Sql.Language's shared Types module supplies built-in
resolution, domain-name and cast rules, the persisted expression walk and the literal and
sequence predicates. The writer's other statements keep their own type,
identifier and DEFAULT helpers: one file can spell a type two ways or refuse a bad DEFAULT
with two reasons. Converging CREATE TABLE and ADD COLUMN rendering with the engine, including
their DEFAULT guard limits and keyword quoting, and sharing index rendering are tracked by #1860.

ALTER DEFAULT admission shares the engine's scalar carrier, literal-only and persisted-sequence
checks, with the normal declaration nesting limit and the higher ceiling for its grouping guard.
The SDK binding raises `DatabaseException` with the engine's text and SQL diagnostics.
Invalid declarations and unsupported rendering carry CS03059, nonliteral defaults CS03105,
sequence use CS03074 and a failed round trip CS05060. The binding raises
`InsufficientExecutionStackException` on stack exhaustion. It reparses rendered literals at
the ceiling and requires a render fixed point. The engine also compares expression trees.
The task parses both forward and rollback statements at the engine's ceiling before accepting
each lowered step. It retains the parser diagnostics and uses the first error in the message.
The shared lowering adds the operation context, and the task reports COHDBSDK206 before either
file is written. The task takes no engine reference or internal visibility grant.

DEFAULT-only SET/DROP changes retain the planner's destructive-change opt-in requirement.
Physical rewrites drop an old default before TYPE, set the target default next and change
nullability last. Compatible facets keep the engine's full-definition ALTER. Files carry forward
statements only, with no compensation text; the rollback text is validated but never written.
Domain columns name the declared domain. The engine validates domain registrations, stored
values and default bounds. ALTER TABLE metadata and constraints keep their existing refusals.

The SDK writer and `SqlMigrationScriptGenerator.Generate` check for a built-in assignment
path before emitting TYPE. They cannot supply a conversion expression. An explicit cast
alone is insufficient. If the check fails, the lowering reports `CS02064` and the task
reports `COHDBSDK206` without writing either file. Both writers refuse a change that needs
an application cast. Joint publication can use that cast from the engine's catalog.

Typed schema application publishes jointly, including empty, inline and DEFAULT-only plans (#1778).
Every generated migration has a header explaining that the SQL file applies per statement.
An empty plan writes no file (COHDBSDK204). Files do not reproduce runtime publication or receipts. Applied-history rollback
classification happens in the engine before rendering (#1779), so the forward writer needs no
history access. Formats, runtime SQL statement text and compiled schema contracts are unchanged.

The golden corpus pins engine forward and compensation SQL and refusals for every storage type,
TYPE/DEFAULT/nullability combinations, compatible facets, domains, absent/NULL/equivalent defaults,
parse failures, invalid payloads and type spellings. It also pins CREATE TABLE, ADD COLUMN,
CREATE INDEX and constraint text for keyword, reserved, mixed-case, non-ASCII and quote-bearing
identifiers. SDK parity covers every declaration-reachable ALTER shape, including refusal reasons;
separate boundary checks pin raw metadata that declarations reject. Real-engine round trips compare
catalog columns and values on empty/populated tables with inline migration enabled or disabled.
The populated deferred variant asserts ProvisioningStop's Deferred outcome and DeferredStepBound, proving that the
provisioning worker claimed the migration. Structural traversal, DEFAULT-reader and type-resolution
checks pin the engine's separate helpers against the shared module. Resource equality checks cover
every key used by both migration bindings and the task's statement parser. The shared-source guard
derives every linked module from the SDK Tasks and Database.Sql CohesionSharedSource items and refuses
static constructors and module initializers, including aliases collected across each module's files.
Static field and property initializers remain allowed outside the schema modules, whose stricter guard
checks static classes, const fields, expression-bodied static properties, locks, events and constructors,
alongside explicit consumer opt-ins.

## Verification

SDK-local tests evaluate the real target imports for SQL and KeyValuePair, the artifact directory
and manifest defaults, the manifest as the model target's output and the artifact check ahead of
it, the migration target's parameters, and the fallback diagnostic for unknown/case-mismatched
selectors. Task tests cover static/runtime canonical JSON and hash parity for both anchors, one
artifact per database and the manifest, removal of an undeclared database's artifacts while a
foreign `*.schema.json` stays, the hosted `AddSqlEngine` shape, the unanalyzable-name and file-name
refusals, duplicate and missing declarations, the principal refusal, domain and column-type parity and refusals
(`COHDBSDK108`), invalid C# schema diagnostics, per-database SQL migration numbering, the
one-database default and dialect output, and the KeyValuePair compilation and migration errors.
Migration task tests refuse v7 temporal artifacts and baselines with COHDBSDK206 at schema.format,
name v8 and the rebuild remedy, and verify that every input byte remains unchanged and no migration
file is written. The SampleHost end-to-end test in
`Database.Testing` checks the remaining link: the SDK's hash equals the hash the running host
recorded when its engine build provisioned the database. Packaging remains governed by the
repository's SDK pack contract; Microsoft.Build host assemblies are excluded from the shipped task
dependency closure.

## E4 script artifact decision

The runtime schema add-on calls `PlanForScript`. SDK export continues to use `Plan` and its
existing SQL writer, including column-order comparisons, domain annotations and unsupported
operation checks. A column inserted mid-declaration appends on a migrated runtime database.
Use explicit SELECT and INSERT column lists in application SQL. The runtime history table
and receipt identities have no place in the generated SQL file.

Declared scripts are outside the SDK's typed schema artifact. They require runtime statement
receipts and checksummed history that generated SQL alone cannot establish. The extractor emits
COHDBSDK110 for both `SqlDatabaseBuilder.Script` and `SqlDatabaseBuilder.Scripts`.
It never invokes a supplier. A migration file carrying a script without its receipt would
leave a Verify-mode application unable to start, and a later Apply run would execute the
script a second time. Typed runtime/SDK document and hash parity
remain unchanged; this decision requires no schema-document format bump. The owner kept the refusal
(decision 82, 2026-10-15).

**Scripts with SDK migrations, today.** Declare the scripts in a separate small executable that does
not set `CohesionDatabaseProject`: it declares the same database with the same typed schema plus its
`Script(...)` or `Scripts(...)` calls, and runs once in Apply mode during deployment. The application keeps the SDK
pipeline and the typed schema only, and starts in Verify mode. Verify checks receipts only for the
scripts the application itself declares, and typed reconciliation tracks script-created objects, so
the migrator's tables, functions, domains and data serve the application without drift. The SQL
engine test `BuildAsync_VerifyWithoutScriptsAfterScriptedApply_ShouldAcceptTheScriptsObjects` pins
this. Making the pipeline itself script-aware (an artifact carrying each script's name, digest and
body, applied through a receipt-aware runner rather than plain SQL files) is
[#1504](https://github.com/assimalign/cohesion/issues/1504).

## Type modifier parity (#1438)

The extractor links the stateless internal Sql.Language/shared/Types/SqlTypeModifiers through
CohesionSharedSource, alongside the schema package and engine. Column SQL text and Decimal(p,s)
use one mapping and rule (named Decimal arguments bind by parameter name in either order):
p 1..28, s 0..p, string/binary length 1..10485760, and FLOAT binary precision 1..53.
Temporal precision is recognized but unsupported; other types and domain references take no
modifiers. Omitted bounds stay unbounded. Invalid declarations emit COHDBSDK106
with their table/column or domain name and source location, and write no schema artifact. The
compiled-schema validator also covers raw metadata. No new diagnostic id or public API is added;
valid artifacts and hashes retain runtime parity. Declared scripts remain COHDBSDK110 because
only runtime provisioning owns their receipts.

Decimal scale normalization is shared too: precision with an omitted scale means zero. The
compiled-schema snapshots normalize raw records before validation and hashing, so SDK artifacts,
runtime declarations and raw compiled metadata cannot disagree about that default.

The same SQL text rule admits FLOAT(p) for 1..53 bits (1..24 selects Float32, 25..53 Float64 at
engine resolution). Temporal precision is recognized but unsupported and reports COHDBSDK106
with CK00001 in its detail, naming the column and modifier; malformed or invalid modifiers
retain CS00005 in that detail. No artifact is written on either refusal. The existing diagnostic
ids and runtime/SDK canonical-document parity remain unchanged.

INTERVAL field qualifiers and ranges, with optional precision on SECOND, are recognized by the
same linked grammar. Extraction reports COHDBSDK106 with CK00001, naming the column and full
qualifier, even without precision; no artifact is written. DIALECT.md lists all accepted spellings
and the unimplemented field restriction/rounding semantics.


## Shared defaults and diagnostic resources (#1470)

The Defaults shared module resolves incompatible-value text through a consuming-assembly-local
`SqlDefaultLiteralErrorMessages` binding to the generated internal resource accessor. SQL schema
and SDK extraction therefore retain identical ArgumentException text and the `value` parameter,
without a resource lookup on successful rendering. SQL explanatory message fragments also use
resources. SDK compiler identifiers remain `COHDBSDK`; embedded runtime identities use `CK00001`
for language syntax and `CS03101` for unsupported principal declarations. Schema format remains
`cohesion/database-schema/v13`; SQLSTATE, wire, diagnostics carriers and public APIs are unchanged.


The shared Types module also binds modifier-refusal templates to each consumer's own generated
resources through internal `SqlTypeModifierErrorMessages`. Unsupported type/modifier text and
codes are preserved. Numeric modifier spelling remains invariant SQL text; message templates
format with the current culture. Successful type validation adds no resource lookup.

## Rules audit after main cleanup

The migration-ordinal refusal uses the generated ErrorMessages accessor with its existing text
and COHDBSDK206 reporting boundary. Assembly-local Defaults/Types bindings live under Internal
and retain the linked owning namespaces. Private fixture constants use repository casing;
compiler identifiers, generated artifact contents, schema format and extraction behavior are unchanged.

MSBuild item declarations use one item type per group while retaining their original order and conditions. Sdk.Database.props carries task wiring and CohesionDatabase properties only; retired orchestration properties and endpoint/probe/mount defaults are removed (#1785). Schema artifact ownership and FileWrites registration are unchanged. Compiler preview settings come from the shared build; the task and test projects retain their explicit AOT contract.

## Error message producers and catalog carriers

Migration error factories and their refusal reasons, portable type-identity refusals, and
compiled-schema source-writer refusals use generated ErrorMessages resources. Their original
exception types/text and outer COHDBSDK compiler identities remain unchanged. Generated SQL,
portable metadata identities and other artifact content keep their invariant spellings.

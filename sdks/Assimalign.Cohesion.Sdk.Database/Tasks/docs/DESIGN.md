# Database SDK Design

## Boundaries

The SDK uses Roslyn to bind the consumer's C# and extract one declaration per
database. It never invokes the consumer. The engine and its schema migrations
add-on are metadata references from the consumer. The task identifies their
registration methods by symbol and assembly, including extension blocks and
explicit static calls. A database name must satisfy the shared database file
name rule and be unique across engines in the project, ignoring case.

MSBuild runs the tasks. The task and Roslyn assemblies stay out of the
application's runtime dependencies. The SDK ships `Database.Sql.Schema`,
`Database.Sql.Language`, `Database.Documents.Language` and `Database.Graph.Language`
beside the task assembly under the `COHLIB001` same-area rule. The schema
package renders SQL migrations. The language packages parse statements
without loading an engine, a migrations add-on or storage into MSBuild.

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

The anchors are `SqlSchema.Create`, `SqlSchema.Compile` and an inline
`AddDatabase(name, configure)` callback. For the latter, the task combines every
`Schema`, `Domain` and `AllowDestructiveChanges` call on the bound database
parameter. Passing a complete `SqlSchema` to a registration leaves its factory
as the sole producer. Inline schema and table callbacks have their own bound
parameters. The extractor follows direct call chains including parentheses and
resolves named arguments by parameter. Roslyn evaluates constants across files.

Use `SqlDatabaseBuilder` for principals and provisioning as well as schema
registrations. Properties, locals, loops, nested lambdas, local functions and
project helpers can configure the database. The extractor follows a direct chain through engine
methods that return the same builder, including `AddPrincipal`, `Script` and
`Scripts`. The separate script rule still applies. A registration in a loop,
nested lambda or local function gives `COHDBSDK108`. Passing the builder to a
method in another assembly also gives `COHDBSDK108`, except for the SQL engine
and the migrations add-on. A second pass reports `COHDBSDK102` at an inline
registration on a local copy or in a helper.

All builders from `Database.Sql.Schema` require direct calls on the callback
parameter. This includes the parameters of `SqlSchema.Create` and
`SqlSchema.Compile`. Storing a builder, passing it to a helper, capturing it or
using it in a loop gives `COHDBSDK108`. The extractor visits both arms of an
if statement. Column lists accept literal arrays and collections of constant
names. The task runs before the C# compiler. It reports missing or invalid
constant arguments at the call.

`CSharpSchemaExtractor` applies the extracted arguments to the schema library's
builders. `CompiledSchemaSourceWriter` calls the same `SqlSchema.Compile()` as
runtime provisioning. The schema compiler resolves all qualified references,
checks complete unique keys and column names in CHECK and index predicates,
and renders defaults after binding storage. The extractor records source locations by declaration path, including distinct
locations for a foreign key and its reference. A failed build names the call,
file and line.

The extractor replays `BTree` and both `FullText` overloads. It passes each
B-tree option to the runtime builder in source order. Column names can be
separate arguments, array elements or collection elements. The configuration
overload takes a string and an array. The task records locations for each
option and each named key. A nonconstant index argument gives `COHDBSDK104`
at the call. The v14 document and hash include the method, key orders,
uniqueness, included columns, predicate and full-text configuration.

| Code | Meaning |
| --- | --- |
| `COHDBSDK100` | A source, query file or reference could not be read, or the language version is unknown. |
| `COHDBSDK101` | No schema declaration was found, or a database name (compared ignoring case, across every engine of the project) has more than one. |
| `COHDBSDK102` | A name must be a non-empty constant. An inline registration needs a direct chain from the parameter of a constant-named `AddDatabase` call. Database names and nonblank migration selectors must satisfy the shared `DatabaseFileNames` rule. An invalid selector names `CohesionDatabaseName`, quotes its trimmed value and gives the rule and reason. |
| `COHDBSDK103` | A declaration callback needs an inline lambda. |
| `COHDBSDK104` | A column list, modifier, action or literal needs constant arguments. |
| `COHDBSDK105` | Duplicate declaration or incompatible registrations. |
| `COHDBSDK106` | Invalid compiled schema, including missing types, invalid modifiers, wrong defaults and dangling references, or unavailable model compilation. |
| `COHDBSDK108` | A schema builder leaves its direct chain, is captured or is used in a loop. A database registration occurs in a loop or nested function. A method outside the project, engine or migrations add-on receives the database builder. |
| `COHDBSDK109` | Default requires a C# constant. Use DefaultSql for a SQL literal. |
| `COHDBSDK110` | The project declares a runtime SQL script or script supplier during schema compilation. |
| `COHDBSDK111` | A statement in a query file has a syntax error. The message includes the language and parser diagnostic code. |
| `COHDBSDK112` | A query file contains invalid UTF-8 without a UTF-16 or UTF-32 byte order mark. |
| `COHDBSDK113` | A `CohesionQueryFile` has an extension other than `.csql`, `.coql` or `.cgql`. |

### Outputs

| Name | Default | Meaning |
| --- | --- | --- |
| `CohesionDatabaseSchemaOutputDirectory` | `$(IntermediateOutputPath)cohesion/database/` | Holds `<database>.schema.json`, the canonical `SqlCompiledSchema` JSON, and `<database>.schema.sha256`, the lowercase SHA-256 of its exact UTF-8 bytes, for every declared database. |
| `schemas.manifest` | In the output directory | The databases whose artifacts the task wrote, one name per line. |
| `CohesionDatabaseSchema` items | Set by `CohesionDatabaseCompileSchema` | One per database the manifest lists (its schema document, full path), with `DatabaseName` and `HashPath` metadata, for downstream targets. |
| `Schemas` task output | `CompileDatabaseSchemaTask` | One item per database, named for it, with `Hash`, `SchemaPath` and `HashPath` metadata. |

The runtime and SDK both write `cohesion/database-schema/v14`. The canonical
document sorts non-default schemas by name and tables by schema then name using
ordinal comparisons. Column order is significant. External domain and enum
columns have null storage until resolved by the engine. Reading an incompatible
artifact or migration baseline reports COHDBSDK206 with the schema.format
refusal and remedy. Runtime deserialization uses SqlSchemaValidationException with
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

## Query files

One application can host several engines. Query files work with any
`CohesionDatabaseModel` and with or without schema compilation.
`Sdk.Database.props` declares the `CohesionQueryFile` glob early so a project
can remove or update a file. The glob respects `EnableDefaultItems` and the
.NET SDK's default exclusions. The SDK always imports `Sdk.Database.QueryFiles.targets`.
It copies the final items to hidden `AdditionalFiles` and exposes their logical
paths to Roslyn as `CohesionQueryFilePath`. The normal `None` item keeps each
file visible in editors.

The [Database generator](../../../../analyzers/Assimalign.Cohesion.SourceGeneration.Database/docs/DESIGN.md)
turns each path into a C# constant. The physical extension selects `SqlFiles`,
`OqlFiles` or `GqlFiles`, ignoring case. A `Link` changes the name inside that
class. Each language has its own source and its own name checks. A misspelled
name fails at compile time. Constants need no runtime file access or resource
lookup. They share the program's string literal budget.

The SQL engine hashes the exact script text. A switch between CRLF and LF on
checkout would otherwise change the receipt hash and give `CS03201`. The
generator converts CRLF and lone CR to LF and leaves all other text intact.
The task requires UTF-8 unless a byte order mark selects UTF-16 or UTF-32.
This avoids a machine-dependent fallback when the compiler reads the file.

Before `CoreCompile`, `CheckQueryFilesTask` creates each parser on first use.
It checks each statement and ignores warnings and notes. Only a semicolon
token ends a statement. Quoted text and comments can contain semicolons.
The task adds the statement's start to each diagnostic offset to locate
the error in the original file.

The task and `SqlDeclaredScript` share the SQL splitter in
`Database.Sql.Language/shared/Scripts`. It omits the terminator and keeps
leading whitespace. A bare semicolon in `BEGIN ATOMIC ... END` splits the body
just as it does in `Script`. The task uses the maximum SQL expression nesting
limit. The engine applies script permissions and execution rules.

OQL and GQL follow the editors. The task keeps the terminator and trims
surrounding whitespace. It uses each language's lexer options. The GQL
profile recognizes `<-` so the dashes in `<--` cannot start a comment.
Both parsers allow calls to functions that the application can register at
run time. The SDK never executes these queries or registers them as scripts.

The check skips design-time builds. The SDK records the input paths in
`$(IntermediateOutputPath)cohesion/queries.inputs` and rewrites the list only
when it changes. The list, the files and the task assembly are inputs.
Adding a file with an old timestamp therefore triggers a check too.
The target deletes `queries.checked` before checking and creates it only on
success. A failed check runs again next time. MSBuild tracks both files
for cleanup.

## Migrations

`CohesionDatabaseCreateMigration` first compiles the desired schemas, then works on one database,
named by `CohesionDatabaseName` (compared ignoring case), which a project that declares exactly one
database may omit. The task trims the property, including line breaks, and treats a blank
value as omitted. A value that still breaks the database name rule gets `COHDBSDK102`.
Without a selector in a project that declares more, the target fails with
`COHDBSDK207`, and with a name the manifest does not list with `COHDBSDK203`; both list the
declared databases. Each database numbers its own migrations in `$(CohesionDatabaseMigrationsRoot)/<database>/`
(default `Migrations/<database>/`), so two databases never share an ordinal sequence or a file
name. The folder is found by its name ignoring case, as database names compare, so a declaration
renamed only in case (`Sales` to `sales`) keeps its history on a case-sensitive file system too
(#1392); a new folder takes the declared spelling, and two folders that match one database fail
the target with `COHDBSDK208`. A required, sanitized `CohesionDatabaseMigrationName` is combined with the next four-digit
ordinal. The task compares the newest `NNNN_name.schema.json` baseline with the compiled
target. The first migration starts from an empty catalog. It prepares both files before
creating the directory and writes the SQL and the canonical target document as a pair.
An invalid baseline, an ordinal past 9999 or an I/O failure reports `COHDBSDK206`.
`KeyValuePair` has no SQL migration artifact.

### Script text and policy

The task calls [`SqlSchemaMigrationPlanner.PlanForScript`](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema/docs/DESIGN.md#planning-a-forward-only-script)
once. The callback supplies exactly the forward statements the migrations add-on receives for
the same documents. The task parses each statement with `SqlQueryParser` at the dialect ceiling
and writes it unchanged with an LF terminator. Four comment lines give the migration name,
source hash (`<empty>` for an initial migration), target hash and independent commit rule.
The file uses UTF-8 without a BOM.

The schema renderer qualifies tables with their schema, quotes reserved and function names, and writes
explicit `NULL` or `NOT NULL`. Primary keys are named table constraints. CREATE and DROP omit
existence guards. Declared domains precede use. Indexes, checks and foreign keys follow their
dependencies. A type rewrite drops an old default before TYPE, then applies the target default
and nullability. Compatible facets can use a full column definition.

The desired schema must opt into destructive changes, including required column additions,
default changes, adding a primary key to an existing table and removing or replacing one. A
required addition also needs a non-null literal default. Same-name domain redefinition
fails even with opt-in. Moving a table to another schema drops its rows. Named schemas
are created before use and dropped with RESTRICT after their tables. Existing columns keep their
physical positions. New columns append in declaration order. A pure reorder produces an empty
plan (`COHDBSDK204`) and leaves both files unwritten.

Planning and rendering failures reach MSBuild with the SQL diagnostic code and the
`SqlSchemaMigrationException` message, including any operation context. Examples include
`CS03105` for a policy refusal, `CS02055` for incompatible built-in storage, `CS02064` for a
missing assignment cast and `CS03074` for a persisted sequence operation. DEFAULT declarations
use the language's normal nesting limit. The grouping guard and canonical reread use the
higher ceiling. The engine resolves registered domains and checks values when executing DDL.

The compiler owns default rendering and modifier validation. Only Sql.Schema compiles
`MigrationLowering`. Its tests pin raw payload diagnostics and forward and compensation SQL
in the migration golden corpus. SDK tests compare the complete file bytes for compiled
document pairs, reparse the statements and exercise both add-on registration forms against
empty and populated tables. Shared-source guards check consumer opt-ins and statelessness.
Resource checks cover the remaining shared bindings and the task's statement parser.

## Verification

SDK-local tests evaluate the real target imports for SQL and KeyValuePair, the artifact directory
and manifest defaults, the manifest as the model target's output and the artifact check ahead of
it, the migration target's parameters, and the fallback diagnostic for unknown/case-mismatched
selectors. Task tests cover static/runtime canonical JSON and hash parity for both anchors, one
artifact per database and the manifest, removal of an undeclared database's artifacts while a
foreign `*.schema.json` stays, the hosted `AddSqlEngine` shape, the unanalyzable-name and file-name
refusals, duplicate and missing declarations, builder escapes (`COHDBSDK108`),
domain and column-type parity, invalid C# schema diagnostics, per-database SQL migration numbering, the
one-database default and dialect output, and the KeyValuePair compilation and migration errors.
Migration task tests refuse v7 temporal artifacts and baselines with COHDBSDK206 at schema.format,
name the current format and the rebuild remedy, and verify that every input byte remains unchanged and no migration
file is written. The SampleHost end-to-end test in
`Database.Testing` checks the remaining link: the SDK's hash equals the hash the running host
recorded when its engine build provisioned the database. Packaging remains governed by the
repository's SDK pack contract; Microsoft.Build host assemblies are excluded from the shipped task
dependency closure.

## E4 script artifact decision

The add-on wraps the shared DDL in history management. It creates
`dbo.__cohesion_schema` on the first transition and inserts the new revision last,
even for a declaration-only reorder. The SDK file contains only the header and DDL.
Applying it directly cannot establish the add-on's history or script receipts.
Use explicit SELECT and INSERT column lists in application SQL because physical
column order can differ between fresh and upgraded databases.

Declared scripts are outside the SDK's compiled schema artifact. They require runtime statement
receipts and checksummed history that generated SQL alone cannot establish. The extractor emits
COHDBSDK110 for both `SqlDatabaseBuilder.Script` and `SqlDatabaseBuilder.Scripts`.
It never invokes a supplier. A migration file carrying a script without its receipt would
leave a Verify-mode application unable to start, and a later Apply run would execute the
script a second time. Typed runtime/SDK document and hash parity
remain unchanged; this decision requires no schema-document format bump. The owner kept the refusal
(decision 82, 2026-10-15).

**Scripts with SDK migrations, today.** Declare the scripts in a separate small executable that does
not set `CohesionDatabaseProject`: it declares the same database with the same compiled schema plus its
`Script(...)` or `Scripts(...)` calls, and runs once in Apply mode during deployment. The application keeps the SDK
pipeline and the compiled schema only, and starts in Verify mode. Verify checks receipts only for the
scripts the application itself declares. The add-on verifies the recorded document
independently of manual scripts. Making the pipeline itself script-aware (an artifact carrying each script's name, digest and
body, applied through a receipt-aware runner rather than plain SQL files) is
[#1504](https://github.com/assimalign/cohesion/issues/1504).

## Error message producers and catalog carriers

The task uses generated ErrorMessages resources for file handling, statement parsing,
and compiled-schema output. Sql.Schema owns migration policy
and rendering diagnostics. The SDK forwards their codes and messages.

# Assimalign.Cohesion.Database.Sql.Schema — Design

## Declaration and compilation

`SqlSchema.Create(name, configure)` checks the database file name before invoking
the callback. A `SqlDatabaseSchemaBuilder` holds the database-wide domains and
destructive policy and creates one `SqlSchemaBuilder` per SQL namespace. The
migrations add-on starts a builder with `Create(name)` and takes its `Build()`
snapshot during provisioning. Retaining a builder cannot modify that snapshot.
`SqlSchema.Compile(name, configure)` combines declaration and compilation.

Names are strings. The compiler resolves domains and tables after all callbacks
have completed. It compares table identities as pairs of case-insensitive schema
and table names. A period inside an identifier belongs to that identifier.
A second schema with the same name throws at registration. All spellings of
`dbo` select the default schema. The engine reserves `INFORMATION_SCHEMA` and
`COHESION_SCHEMA`. Empty names, embedded double quotes and NUL are rejected.
A named schema may contain no tables.

`SqlSchemaCompiler` and the document validator collect errors with paths such as
`schemas.Sales.tables.Orders.columns.Total`. Default-schema paths start with
`tables`. Missing types, kinds, references and index columns are incomplete.
Repeating a type, default, constraint kind or column is a duplicate. The primary
key, indexes, unique constraints, foreign keys and checks share one name space per
table. Key and index columns must exist and occur only once. A primary key forces
its columns to NOT NULL in SQL. Other columns are nullable unless marked required.

## Document and identity

The immutable `cohesion/database-schema/v14` document contains the database name,
policy, types, non-default schema names and tables. Each table records its schema.
A foreign key records the target schema and table. Source-generated JSON metadata
keeps serialization compatible with NativeAOT. The SHA-256 digest covers the
canonical UTF-8 document. Schema names sort ordinally. Tables sort by schema then
name, also ordinally. Column order contributes to identity. Earlier formats fail
the format check. Rebuild artifacts after a package upgrade and preserve the data
before recreating a database with an incompatible history record.


## Planning a forward-only script

`SqlSchemaMigrationPlanner.PlanForScript` uses the same document diff, safety classifications
and destructive opt-in as `Plan`. It ignores changes to surviving column positions. The
[SQL schema migrations add-on](../../Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/DESIGN.md)
records a new hash even for an empty operation list. Physical column positions determine
`SELECT *` and `INSERT` without a column list. Specify the columns explicitly to keep fresh
and upgraded installations equivalent.

The SDK calls `PlanForScript` with the latest migration baseline and the compiled target.
For the same two documents the add-on and SDK receive identical forward statements in
execution order. The SDK adds four comment lines and parses every statement at the dialect
ceiling before writing the file pair. Only the add-on creates the history table and appends
the revision record. Both plans take their source and target hashes from the documents.

The optional statement receiver keeps the source and desired hashes and ordered operations
available as a normal migration plan. The renderer validates the entire plan before invoking
the receiver. One ALTER operation can lower to several statements. The renderer preserves
named primary keys, emits CREATE and DROP DOMAIN, and can add, drop or replace a primary key.
Changing an existing domain under its own name fails before emission (`CS03105`).
Required additions need a non-null literal default. SQL has no physical
column-reorder operation. An order-only change produces an empty script plan. The SDK
reports `COHDBSDK204` and leaves the latest baseline in place. When other changes accompany
a reorder, only those changes count toward the destructive-change gate.

The scheduler discovers foreign keys whose columns change type or whose parent unique index
will be replaced. It suspends and rebuilds them even if the declaration is unchanged. A stable
topological order prefers new domains, tables, nullable additions and independent checks.
Prerequisite removals precede type changes, required additions and replacements. Dependent
indexes, checks, keys and references follow their prerequisites. Other constraint and index
removals precede column and table drops. Unused domains drop last. Edges between successive
additions preserve their relative declaration order even when their nullability differs.

`SqlSchemaScriptRenderer` owns the statement text. CREATE and DROP statements omit
existence guards. The renderer qualifies each table with its schema, quotes reserved names and
function names, and emits a named table constraint for each primary key. This assembly
never opens a database. The add-on assembles the history record and reconciles receipts.
Only the SQL engine binds statements to live objects and validates existing rows.

`AddSchema` emits CREATE SCHEMA before use, even for an empty schema. Foreign
keys follow both tables and their target keys, which permits cycles. References
are removed before their dependencies. `DropSchema` follows table drops and emits
DROP SCHEMA with RESTRICT. The default schema never needs either operation.
Moving a table to another schema creates a new table and drops the source,
losing all its rows. Both a table drop and a schema drop require destructive opt-in.

### Changing a primary key (#2266)

A key that the desired document renames, moves to other columns or removes is dropped and,
when the document declares one, added again. A key change is Destructive, so a declaration
without `AllowDestructiveChanges()` is refused (`CS03105`) with a text that names the key and
its table. The dropped key travels as a `DropIndex` operation named for the key, which the
renderer writes as `ALTER TABLE t DROP CONSTRAINT k`. The engine models a key as an index
named for it, so the add-on's collision check already frees the name of a key that the plan
drops, and no public operation kind was added. The engine refuses `DROP INDEX` on a key's
index, which is why the statement is DROP CONSTRAINT. The new key stays the `AlterTable`
operation (`ADD CONSTRAINT k PRIMARY KEY (...)`).

The scheduler orders one table's key change as follows: the foreign keys that reference the
old key, then the old key, then the column and type changes, then the new key, then the
foreign keys again. A foreign key the document keeps is suspended and rebuilt like one whose
parent unique index is replaced. The engine keeps a key column NOT NULL whatever the document
declares, so the planner diffs key columns as NOT NULL on both sides. A column that joins the
new key is made NOT NULL before the key is added. A column that leaves the old key becomes
nullable after the old key is gone, and only when the desired document declares it nullable.

Each statement commits on its own. When the new key meets NULL or duplicate values, the script
stops at the column change or at ADD CONSTRAINT, and everything before it has committed: the
foreign keys that referenced the old key and the old key itself are gone, and the columns that
changed keep their change. The table then has no primary key until the data is corrected and
the migration runs again. The retry resumes at the statement that failed.

## TYPE migration safety (#1447, SQ-A3)

Same-name domain changes compare their effective storage facets on every referring column.
TYPE safety is proved without rows: exact integer widening, exact integer-to-float widening,
REAL to DOUBLE and same-type facets preserving the entire source range can be Safe. Narrowing
length, precision or scale, rounding and every unproven conversion require destructive opt-in.
Domain conversions remain conservative, including schema-declared domains: the engine can retain
application casts that this assembly cannot inspect. Metadata-only changes keep their existing policy.
The planner requires destructive-change opt-in for each transition under the same rules,
including a return to a previously applied declaration. The add-on reports CS03105
before supplying a refused script.
The SDK and runtime use the same canonical schema format.

## Index methods

`Index(name)` selects a name in the table. Choose `BTree` or `FullText` once.
The v14 document records the method, ordered columns, key orders, uniqueness,
included columns, predicate and full-text configuration. Each part contributes
to the hash. The reader and compiler validate the same rules. The planner
replaces a changed index under its original name.

`BTree` takes the key columns and returns a `SqlBTreeIndexBuilder`.
`Descending`, `NullsFirst` and `NullsLast` apply to the named keys or to every
key if called without names. The builder resolves
direction and NULL placement together after all calls. Ascending puts NULL
first by default. Descending puts NULL last. `KeyOrders` carries one effective
order per key. An omitted B-tree vector means ASC NULLS FIRST throughout.
Each key accepts one direction and one NULL placement.

`Include` stores extra columns in declaration order. A covering index can have
up to 32 columns across both lists. Names must be distinct across the lists,
ignoring case. Only the keys participate in ordering and uniqueness.
`Unique()` enforces uniqueness on the rows selected by `Where(sql)`.
Omitting `Where` selects every row. A filtered unique index cannot serve as a
foreign key target. Each of these three options can appear once.

The document retains the predicate as written. The validator checks column
references with the same expression walk as CHECK. The renderer reports syntax
errors before supplying any statements. The engine binds the predicate and
checks function volatility and the Boolean result type against its catalog.

`FullText` takes 1 to 32 distinct character string columns. The compiler checks
storage through declared domains. The engine resolves external types.
The analyzer name is `english` by default. The engine also accepts `simple`.
Names compare without case. Full-text indexes have no key orders, included
columns, uniqueness or predicate. The renderer always names the analyzer.

A type change rebuilds indexes that include or analyze the column. It also
rebuilds every filtered index on the table because the document stores no
predicate dependency list. Drops precede ALTER and creates follow it.
Nullability and default changes alone do not trigger this rebuild.

Spatial indexes are absent because the column builder has no GEOMETRY or
GEOGRAPHY type. Adding those types would let the builder support spatial
indexes. A runtime `Script` can create one today.


## Keys and referential actions

`Constraint(name).Unique(...)` produces an unfiltered unique index. Foreign keys
can reference a later table, themselves or a table in any other schema. Without
a schema, `References` selects the referencing table's schema. The engine accepts
the complete column set of a primary key or unfiltered unique index, in any order.
The compiler checks that set, the paired column counts and the known storage types
before planning. The order of the two column lists determines the pairings.

`OnDelete` and `OnUpdate` each default to `NoAction` and also accept `Restrict`,
`Cascade`, `SetNull` and `SetDefault`. Changing either action replaces the foreign
key.

The validator parses each CHECK with the scalar expression reader. It walks the
predicate with `SqlPersistedExpressionWalk` and checks column references against
the declaring table, ignoring case. A column can carry its table name. A missing
column gives `UnknownReference` at `<table path>.constraints.<name>.expression`.
The document keeps the original SQL. If parsing fails, the script renderer
reports the parser's diagnostic before it emits any statements.

## Domains, storage and defaults

The column type verbs select a storage type and optional modifiers. The compiler
uses Sql.Language's modifier validation. Decimal precision is 1 through 28 and
scale is 0 through precision. `CharType` selects fixed-length character storage.
Vector, spatial and array storage are outside the compiled document contract.
`CustomType` accepts a domain or enum identifier. Built-in SQL names, including
names with modifiers, require the corresponding type verb.

`Domain(name).DecimalType(precision, scale)` defines a database-wide decimal
domain. Its columns carry the domain's storage type and facets regardless of call
order. For a type supplied by the engine or a separate script the document leaves
`CompiledSchemaColumn.Type` null. Compilation never consults a database catalog.
The migrations add-on checks that external types exist before a new transition
with operations starts.
Changing to or from unknown storage requires destructive opt-in. The engine
checks the cast.

`Default(value)` holds the value until compilation. `SqlDefaultLiteralRenderer`
uses the column's storage type, falling back to the value's own type for external
types. Invalid values produce an error at the column. Interval defaults use exact
signed seconds. `DefaultSql(sqlLiteral)` supplies SQL text. Equal literal text gives
the same document with either verb. The validator parses literal defaults against
the available storage metadata. The live engine checks external registrations.


## Diagnostics

Sql.Schema owns no EventSource (#1349, reviewed 2026-10-11). Compilation also runs in application
composition through `SqlSchema.Compile`; canonical serialization, validation and migration planning
are in-memory transformations callable at runtime. `SqlCompiledSchemaSerializer.Read`/`ReadAsync`
and `Write`/`WriteAsync` do file I/O, including creating the destination directory on writes. Their
I/O and cancellation failures propagate to the caller unchanged; malformed JSON becomes a
`SqlSchemaValidationException` retaining the original exception. These caller-invoked helpers own
no service or background work and swallow no operational failure. Their caller owns failure
reporting. Database.Sql emits script events when running the scripts supplied by
Sql.Schema.Migrations. The SDK reports compilation through the MSBuild task log.

## Migration diagnostics (#1103)

SERIAL, BIGSERIAL and SMALLSERIAL cannot name declared custom types: the shared rejected-type
rule reports CK00001 with GENERATED BY DEFAULT AS IDENTITY when constructing or compiling
the schema, before an unreachable domain can be provisioned.

`SqlSchemaValidationException` carries a CS03101 diagnostic for each validation error.
`SqlSchemaMigrationException` requires a nonempty diagnostic list. A wrapper passes the
complete diagnostics of its `DatabaseException` cause, including source spans. The message
can add application context. Planner policy refusals carry CS03105 and incompatible plan
payloads or source hashes carry CS03106.

## Shared migration lowering

Only Database.Sql.Schema compiles `shared/MigrationLowering`. The SDK reaches the
renderer through the public planner and needs no engine reference. The schema compiler
links the Defaults module and Sql.Language's Types module.
The schema renderer uses the latter module's built-in resolution, domain-name and cast
rules, expression traversal, and literal and sequence predicates.

`SqlMigrationLowering` owns ALTER COLUMN phase order, rewrite classification, identifier
and type text, and the column definition used by the portable renderer for CREATE TABLE, ADD COLUMN
and full ALTER COLUMN statements. The type resolver checks known storage and normalizes
built-in modifiers. Portable scripts validate domain names and use the declared metadata.
Domain registration and portable scripts use the same rules for native names.

The validator and script renderer use Sql.Language's scalar expression reader.
`SqlMigrationDefaultLiteral` checks the declaration at the normal nesting limit and its
parenthesized form at the higher ceiling. It checks for sequence operations before requiring
a single literal, optionally negated for numbers. The persisted-node walk and literal test
also serve engine binding and planning. The renderer reparses the literal at the ceiling
and requires the same text on the second rendering. Both consumers receive only forward SQL.
The shared-source guard checks module statelessness and explicit consumer opt-ins.

Physical rewrites remove an existing default, emit TYPE without reverse compensation, restore
the declared default and change nullability last. Compatible facets keep the full-definition
statement. A separate default change follows it. Defaults compare canonical literals, preserving
absent/NULL equivalence. Domains render with their declared names and effective metadata.
In a full ALTER COLUMN definition, forward and rollback statements double-quote a type named
`TYPE` in any case, preserving its spelling. The other action words cannot name a type.

When both storage types are known, the renderer checks assignment using built-in casts.
The rule compares storage types. It uses a domain's base type and ignores changes to facets.
It accepts identical storage and implicit or assignment casts. For two arrays it checks
the element types. An array can also convert to TEXT or CHAR. Compiled schemas exclude arrays.
Without an assignment path the renderer reports `CS02064`. Generated SQL cannot supply
a conversion expression. The engine validates stored values when executing each statement.

The golden corpus pins forward and compensation SQL, refusals and non-ALTER DDL.
It includes raw operations that cannot be constructed through a compiled schema.
SDK tests compare the actual file bytes with the header and the planner's statements
for each representable change.

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Debugger inspection

Concrete source types with explicit nonpublic instance state use a private nested DebugView
and debugger display/proxy attributes. The view is the last member in the same type file and
exposes only reviewed public/protected state through read-only properties. Exception and
EventSource types remain excluded. A type with no state to filter keeps its normal member view;
a type whose base supplies both debugger attributes inherits that view.

Inspection does not perform I/O, take lifecycle locks, mutate state, invoke application callbacks,
or materialize lazy results. The additions are debugger metadata and nested helper types; existing
instance fields, runtime operations, error identities, data formats and protocol contracts do
not change. SDK source is outside this rule's scope.

Compiled-schema views expose already constructed declaration metadata. CanonicalDocument
and Hash are omitted: those getters serialize/hash lazily and update computation counters.
Inspection does not call Compile, evaluate a schema callback, or expose private builder records.

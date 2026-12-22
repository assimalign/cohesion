# Assimalign.Cohesion.Database.Sql.Schema — Overview

CompiledSchemaConstraint defaults OnDelete and OnUpdate to NoAction. Foreign keys support
NoAction, Restrict and Cascade for deletes and all five actions for updates. The v13 document
requires both fields. Migration equality includes both actions, index predicates and key orders.

In v13, omitted or zero-filled index key orders mean ASC NULLS FIRST. DESC's default is NULLS
LAST, matching ORDER BY. The migration script renderer preserves these defaults (#1787).

Code-first objects are provisioned into the SQL namespace `dbo`. SQL `CREATE SCHEMA` creates
other namespaces for SQL-authored objects; builders have no namespace-targeting option. A
compiled schema's name identifies ownership independently of a table's SQL namespace (#1030).

SQL's thin schema package provides one-step `SqlSchema.Compile`, the lower-level
`SqlSchema.Create` with the opaque declaration it returns and its own `Compile()`, the
sealed declaration builders, the standalone `SqlCompiledSchema` (format
`cohesion/database-schema/v13`, its canonical document and SHA-256 computed once), its canonical
serializer, SQL migration planning and script rendering. The migrations add-on and SDK
build tooling consume it. The engine and Database area root reference neither schema assembly.
A retained `SqlSchema` keeps its compiled result, so reusing it in subsequent engine builds also
reuses the computed document and hash.

The [script migration add-on](../../Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md)
and the SDK both call `SqlSchemaMigrationPlanner.PlanForScript`. Given the same compiled
documents, the SDK file carries the same DDL in the same order. The SDK adds a comment
header. The add-on handles history and receipts. Each statement commits independently.

Script planning preserves the physical order of surviving columns and appends additions.
Changing declaration order alone updates the add-on's recorded document. The SDK reports
no changes and writes no file for an empty plan. Use explicit SELECT and INSERT column
lists because fresh and upgraded databases can have different physical orders.

Compiled tables, indexes, and constraints are schema-owned. The SQL catalog
persists that ownership and the engine protects those objects from session DDL.

A table declares a CHECK with `table.Check(name, sql)`: the SQL text is kept as written in
the document and hash. The portable renderer checks syntax. The engine binds
registered functions when the generated DDL executes. Pass constant strings, so the SDK can extract it.

A column of a named SQL type is `table.Column(selector, "email")` (a domain the SQL engine
registers, or a built-in name such as `"VARCHAR(320)"`), and `schema.Type<T>(t => t.Decimal(p, s))`
declares a domain named for `T` that every member of `T` uses. The renderer emits
`CREATE DOMAIN` before its first use and `DROP DOMAIN` after its last dependency.
SQL resolves types when executing statements.

`table.Default(row => row.Status, "pending")` declares a string value and renders `'pending'`;
`Default(row => row.Quantity, 7)` renders `7`. The typed API also accepts Boolean, nullable,
numeric, char, enum, date/time, Guid and binary values, using invariant SQL literals.
TimeSpan defaults use signed total seconds with a `seconds` unit, retaining exact ticks.
`table.DefaultSql(selector, "'pending'")` supplies raw SQL literal text as an escape hatch.
The compiled column keeps the rendered text in `DefaultLiteral`, so equivalent typed and raw
declarations have identical documents and hashes in the [current schema format](DESIGN.md#fixed-length-schema-columns-1437). The SDK uses the same
renderer for C# compile-time constants and directs nonconstant declarations to `DefaultSql`.
The portable renderer checks the literal before supplying SQL. The engine enforces
conversion and column bounds during execution. The [add-on](../../Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/DESIGN.md)
plans retries from the same recorded document and resumes after committed statements.

See [DESIGN.md](DESIGN.md) for boundaries, canonicalization, and AOT decisions.

## Sql diagnostic conventions (#1470)

Exception and diagnostic templates use the project's build-generated `ErrorMessages` resources.
Parameterized templates format with the current culture; abort/cancellation templates used in
normal cleanup are cached. The [Database error-code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md)
assigns this family its two-letter prefix and categorized five-digit identities.
Existing SQLSTATE meanings, numeric wire error kinds, frame layouts and disk formats are preserved.
Structured diagnostics keep their code outside the message. Compiler diagnostic identifiers and
standard .NET argument guards retain their own contracts.


## Shared defaults and diagnostic resources (#1470)

The Defaults shared module resolves incompatible-value text through a consuming-assembly-local
`SqlDefaultLiteralErrorMessages` binding to the generated internal resource accessor. SQL schema
and SDK extraction therefore retain identical ArgumentException text and the `value` parameter,
without a resource lookup on successful rendering. SQL explanatory message fragments also use
resources. SDK compiler identifiers remain `COHDBSDK`; embedded runtime identities use `CK00001`
for language syntax and `CS03105` for unsupported principal declarations. Schema format remains
`cohesion/database-schema/v13`; SQLSTATE, wire, diagnostics carriers and public APIs are unchanged.


The shared Types module also binds modifier-refusal templates to each consumer's own generated
resources through internal `SqlTypeModifierErrorMessages`. Unsupported type/modifier text and
codes are preserved. Numeric modifier spelling remains invariant SQL text; message templates
format with the current culture. Successful type validation adds no resource lookup.

## Rules audit after main cleanup

Assembly-local Defaults/Types resource bindings live under Internal while preserving their
linked owning namespaces. Canonical documents, hashes and format
cohesion/database-schema/v13 are unchanged.

## Debugger inspection

Concrete source types with explicit nonpublic instance state use a private nested DebugView
and debugger display/proxy attributes. The view is the last member in the same type file and
exposes only reviewed public/protected state through read-only properties. Exception and
EventSource types remain excluded. A type with no state to filter keeps its normal member view;
a type whose base supplies both debugger attributes inherits that view.

Inspection does not perform I/O, take lifecycle locks, mutate state, invoke application callbacks,
or materialize lazy results. The additions are debugger metadata and nested helper types; existing
instance fields, runtime operations, error identities, data formats and protocol contracts do
not change. SDK and Studio source are outside this rule's scope.

Compiled-schema views expose already constructed declaration metadata. CanonicalDocument
and Hash are omitted: those getters serialize/hash lazily and update computation counters.
Inspection does not call Compile, evaluate a schema callback, or expose private builder records.

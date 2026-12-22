# Assimalign.Cohesion.Sdk.Database

`Assimalign.Cohesion.Sdk.Database` layers Database resource defaults and build tooling on the
base Cohesion SDK. A database application keeps each database's schema in C# in `Program.cs`,
declared on the SQL engine builder that provisions it:

```csharp
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

builder.AddSqlEngine("orders-sql", sql =>
{
    sql.AddDatabase("sales", database => database.Schema(schema =>
    {
        schema.Table<Order>("orders", table =>
        {
            table.Key(order => order.Id);
            table.Default(order => order.Status, "pending");
            table.Default(order => order.Quantity, 7);
            table.Default(order => order.Active, true);
            table.DefaultSql(order => order.Placed, "'2026-01-01'");
        });
    }));
    sql.AddDatabase(ReportingSchema.Declaration);   // a SqlSchema.Create("reporting", ...) value
});
```

The build never treats `.sql` or another declarative file as a second schema source.

The SDK emits no resource manifest.

Set `CohesionDatabaseProject` to `true` and select one of the exact model names:

```xml
<PropertyGroup>
  <CohesionDatabaseProject>true</CohesionDatabaseProject>
  <CohesionDatabaseModel>Sql</CohesionDatabaseModel>
</PropertyGroup>
```

`Build` statically analyzes the schema declarations without invoking the application's entry
point. Each database has one declaration. Use an inline lambda on the callback parameter of
`sql.AddDatabase("<name>", database => ...)` with `database.Schema(schema => ...)` or
`SqlSchemaExtensions.Schema(database, schema => ...)`. The SDK also accepts a named
`SqlSchema.Create(...)` or `SqlSchema.Compile(...)` call. Passing a reusable schema to
`Schema` or `AddDatabase` keeps the factory as the single declaration. A schema built in
a helper method that receives the `SqlDatabaseBuilder` works at run time but fails the build
(`COHDBSDK102`); declare a reusable schema as a `SqlSchema.Create(...)` value instead. A database
name is unique across every engine of the project, and a schema principal fails
the build (`COHDBSDK108`). SQL has no principal or grant DDL. The add-on refuses
these operations before supplying a script (`CS03105`). A table's
`table.Check("ck_name", "LENGTH(Name) > 0")` is read as two string constants. The extractor preserves the
text, including calls to functions registered with the engine. Migration generation
checks its syntax. The engine binds the function when it executes the constraint statement. Every declared database gets
its own canonical schema document,
`$(IntermediateOutputPath)cohesion/database/<database>.schema.json`, and its lowercase SHA-256
hash, `<database>.schema.sha256`, listed in the directory's `schemas.manifest`. The directory can
be overridden with `CohesionDatabaseSchemaOutputDirectory`; the build removes the artifacts of a
database that is no longer declared and touches no other file in it.

`Default` takes a typed C# value and handles SQL quoting; `DefaultSql` accepts one SQL literal
as written. The SDK accepts compile-time constants for typed defaults, including enum members,
characters, and `null`. A constructor, method call, or other nonconstant value fails with
`COHDBSDK109` and points to `DefaultSql`. Runtime and SDK use the same literal renderer, and a
typed value and its exact `DefaultSql` literal have identical v13 documents and hashes.

Built-in tool sets are `Sql` and `KeyValuePair`. Model names are case-sensitive. SQL migration
generation is explicit and names its database (optional when the project declares exactly one);
each database's migrations live under `Migrations/<database>/`:

```text
dotnet msbuild -t:CohesionDatabaseCreateMigration -p:CohesionDatabaseName=sales -p:CohesionDatabaseMigrationName=add-orders
```

The task compares the latest `.schema.json` baseline with the compiled v13 document
using `SqlSchemaMigrationPlanner.PlanForScript`. For the same two documents the file
contains the exact DDL the [migrations add-on](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md)
runs, in execution order. Four comment lines identify the migration, both hashes and
the independent commit boundary. The task parses each statement before writing the
SQL file and matching baseline. MSBuild loads no SQL engine.

Expect named primary keys, domain DDL, checks, foreign keys and indexes with their
predicates and key orders. CREATE and DROP omit existence guards. Use
`AllowDestructiveChanges()` on the target for changes such as adding a primary key
to an existing table, changing a default or adding a required column. A required
addition needs a non-null literal default. Planning failures report the shared SQL
diagnostic code and reason. Invalid artifacts and earlier baseline formats report
`COHDBSDK206`. Key-value compilation and migration requests fail explicitly.

Surviving columns keep their physical positions and new columns append. Use explicit
column lists in SELECT and INSERT. A pure reorder yields no migration or baseline
(`COHDBSDK204`). The add-on still records that revision. Only runtime provisioning
manages `dbo.__cohesion_schema` and resumes from statement receipts.

Both `database.Script(name, sql)` and `database.Scripts(supply)` depend on runtime receipts.
A project with `CohesionDatabaseProject` set refuses both with `COHDBSDK110`. To use scripts with SDK migrations, declare them in a separate executable that
declares the same database and runs once in Apply mode during deployment, then start the
application in Verify mode ([DESIGN.md](DESIGN.md#e4-script-artifact-decision);
[#1504](https://github.com/assimalign/cohesion/issues/1504) tracks script-aware migrations).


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

The migration-ordinal refusal uses the generated ErrorMessages accessor with its existing text
and COHDBSDK206 reporting boundary. Assembly-local Defaults/Types bindings live under Internal
and retain the linked owning namespaces. Private fixture constants use repository casing;
compiler identifiers, generated artifact contents, schema format and extraction behavior are unchanged.

SDK defaults and migration bookkeeping use separate item groups for each item type. This organization preserves the resource metadata and generated schema/migration artifacts.

## Error message producers and catalog carriers

The task uses generated ErrorMessages resources for file handling, statement parsing,
portable type identity and compiled-schema output. Sql.Schema owns migration policy
and rendering diagnostics. The SDK forwards their codes and messages.

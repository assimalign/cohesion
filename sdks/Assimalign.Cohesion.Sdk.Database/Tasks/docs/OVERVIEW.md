# Assimalign.Cohesion.Sdk.Database

`Assimalign.Cohesion.Sdk.Database` layers Database resource defaults and build tooling on the
base Cohesion SDK. A database application keeps each database's schema in C# in `Program.cs`,
declared on the SQL engine builder that provisions it.

```csharp
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

var sql = SqlDatabaseEngine.CreateBuilder("shop");
sql.AddDatabase("sales", database =>
{
    database.Domain("price").DecimalType(12, 2);
    database.Schema("Sales", schema => schema.Table("Orders", table =>
    {
        table.Column("Id").UuidType().NotNull();
        table.Column("Total").CustomType("price").Default(0m);
        table.Constraint("PK_Orders").PrimaryKey("Id");
    }));
    database.Schema(schema => schema.Table("Notes", table =>
    {
        table.Column("OrderId").UuidType();
        table.Column("Note").TextType();
        table.Index("IX_Order").BTree("OrderId").Include("Note").Where("Note IS NOT NULL");
        table.Index("IX_Search").FullText("simple", ["Note"]);
        table.Constraint("FK_Notes_Orders").ForeignKey("OrderId").References("Sales", "Orders", "Id");
    }));
});
await using var engine = await sql.BuildAsync();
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

The build reads C# without invoking application code. Use one declaration per
database name. In an inline `AddDatabase(name, configure)` callback, all calls
to `Schema`, `Domain` and `AllowDestructiveChanges` contribute to one document.
Each SQL schema has one callback. Omitting the schema name selects `dbo`.
A reusable `SqlSchema.Create` value can be passed to `Schema` or `AddDatabase`
as a complete declaration. `SqlSchema.Compile` also produces an artifact.

Use direct calls on callback parameters, inline lambdas and compile-time constants.
Parentheses, named arguments, constants from other source files and explicit
static extension calls work. Keep all schema builders on their direct call
chains, including those in `SqlSchema.Create` and `SqlSchema.Compile`. Storing,
passing or capturing a schema builder gives `COHDBSDK108`. So does using one in a loop.

The `SqlDatabaseBuilder` in `AddDatabase` also handles logins and provisioning.
That work can use locals, loops, nested functions and project helpers.
You can chain `AddPrincipal` before or after a schema call. Keep schema
registrations on the callback parameter. A registration on a copy or inside
a helper gives `COHDBSDK102`. A registration in a loop, nested lambda or local
function gives `COHDBSDK108`. Passing the database builder to another assembly
also gives `COHDBSDK108`, except for the engine and the migrations add-on.

The [schema compiler](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema/docs/OVERVIEW.md)
checks column types, defaults, references and column names in CHECK and index
predicates. Use constant column names, predicates and analyzer names.
`FullText("Note")` uses the default English analyzer. Give `Default`
a constant or `DefaultSql` a constant SQL literal. `CustomType` names a domain or enum. The
document leaves an external type's storage unknown. Output includes one
`.schema.json` and one `.schema.sha256` per database under
`$(IntermediateOutputPath)cohesion/database/`.

Built-in tool sets are `Sql` and `KeyValuePair`. Model names are case-sensitive. SQL migration
generation is explicit and names its database (optional when the project declares exactly one);
each database's migrations live under `Migrations/<database>/`:

```text
dotnet msbuild -t:CohesionDatabaseCreateMigration -p:CohesionDatabaseName=sales -p:CohesionDatabaseMigrationName=add-orders
```

The task compares the latest `.schema.json` baseline with the compiled v14 document
using `SqlSchemaMigrationPlanner.PlanForScript`. For the same two documents the file
contains the exact DDL the [migrations add-on](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md)
runs, in execution order. Four comment lines identify the migration, both hashes and
the independent commit boundary. The task parses each statement before writing the
SQL file and matching baseline. MSBuild loads no SQL engine.

Migration files preserve B-tree uniqueness, key orders, included columns and
predicates. They name the analyzer for each full-text index. CREATE and DROP
omit existence guards. Use
`AllowDestructiveChanges()` on the target for changes such as adding a primary key
to an existing table, changing a default or adding a required column. A required
addition needs a non-null literal default. Planning failures report the shared SQL
diagnostic code and reason. Invalid artifacts and earlier baseline formats report
`COHDBSDK206`. Key-value compilation and migration requests fail explicitly.

Named schemas are created before their tables and dropped with RESTRICT after
the tables. Moving a table between schemas drops the source and loses its rows.

Surviving columns keep their physical positions and new columns append. Use explicit
column lists in SELECT and INSERT. A pure reorder yields no migration or baseline
(`COHDBSDK204`). The add-on still records that revision. Only runtime provisioning
manages `dbo.__cohesion_schema` and resumes from statement receipts.

Both `database.Script(name, sql)` and `database.Scripts(supply)` depend on runtime receipts.
A project with `CohesionDatabaseProject` set refuses both with `COHDBSDK110`. To use scripts with SDK migrations, declare them in a separate executable that
declares the same database and runs once in Apply mode during deployment, then start the
application in Verify mode ([DESIGN.md](DESIGN.md#e4-script-artifact-decision);
[#1504](https://github.com/assimalign/cohesion/issues/1504) tracks script-aware migrations).


## Error message producers and catalog carriers

The task uses generated ErrorMessages resources for file handling, statement parsing,
and compiled-schema output. Sql.Schema owns migration policy
and rendering diagnostics. The SDK forwards their codes and messages.

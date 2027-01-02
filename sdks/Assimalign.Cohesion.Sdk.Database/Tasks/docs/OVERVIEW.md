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
(`COHDBSDK204`). Automatic migration still records that revision. Only runtime provisioning
manages `dbo.__cohesion_schema` and resumes from statement receipts.

Both `database.Script(name, sql)` and `database.Scripts(supply)` depend on runtime receipts.
A project with `CohesionDatabaseProject=true` refuses both with `COHDBSDK110`.
To use scripts with SDK migrations, declare them in a separate executable that
declares the same database and runs once in Apply mode during deployment, then start the
application in Verify mode ([DESIGN.md](DESIGN.md#e4-script-artifact-decision);
[#1504](https://github.com/assimalign/cohesion/issues/1504) tracks script-aware migrations).

## SQL files

In a Database SDK project with the default `Sql` model, put whole statements in
`.csql` files. No project entry is needed. For example, save the following in
`Changes/FullName.csql`.

```sql
ALTER TABLE Users ADD COLUMN FullName TEXT;
UPDATE Users SET FullName = First || ' ' || Last;
```

Put `ALTER TABLE Users DROP COLUMN FullName;` in `Changes/FullName.rollback.csql`.
The compiler knows both names and their text. A wrong name is a C# error.

```csharp
log.ChangeSet("2027-02-full-name")
   .Sql(SqlFiles.Changes.FullName)
   .Rollback(SqlFiles.Changes.FullName_rollback);
```

The [change log](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Schema.Migrations/docs/OVERVIEW.md#change-log)
can adopt existing objects and runs pending changes when the program starts. You can also pass a file
such as `Seed/Countries.csql` to an existing script registration.

```csharp
database.Script("seed", SqlFiles.Seed.Countries);
```

SQL files work with or without C# schema compilation. Leave
`CohesionDatabaseProject` off for the `Script` example. Its existing
`COHDBSDK110` rule still applies.

Each folder becomes a class inside `SqlFiles`. The file name without its last
extension becomes a string constant.

| Path | Name in C# | Rule |
| --- | --- | --- |
| `Changes/Users.rollback.csql` | `SqlFiles.Changes.Users_rollback` | Replace invalid characters with `_`. |
| `0001_initial.csql` | `SqlFiles._0001_initial` | Prefix `_` if the first character cannot start a name. |
| `class/return.csql` | `SqlFiles.@class.@return` | Escape keywords with `@`. |
| `Changes/Changes.csql` | `SqlFiles.Changes.Changes_` | Append `_` to a member named like its enclosing class. |

Folders that give the same name share a class. If two files, or a file and a
folder, need the same name, `COHDB0001` gives both paths. Rename one or set a
`Link`. Use either slash style. The SDK uses the link first, then the path
within the project. For an outside file without a link, it uses the folders
matched by `**` and the file name.

The usual .NET exclusions apply, including `bin`, `obj` and dot folders.
`EnableDefaultItems=false` turns off the glob. To leave out a folder and add
one shared file, put these items in the project.

```xml
<ItemGroup>
  <CohesionSqlFile Remove="Scratch/**" />
  <CohesionSqlFile Include="../Shared/Common.csql" Link="Shared/Common.csql" />
</ItemGroup>
```

Save files as UTF-8, or use a byte order mark for UTF-16 or UTF-32. Invalid
UTF-8 gives `COHDBSDK112`. CRLF and lone CR become LF. The build checks each
statement and reports syntax errors at the file, line and column with
`COHDBSDK111`. It allows a missing final semicolon. It neither resolves tables
nor executes SQL. Parameters, transactions and user statements can pass this
check even when a particular caller would refuse them.

Keep fragments for `Check`, `Where` and `DefaultSql` in C# strings. The
`Schema` compiler runs before source generation. It cannot see `SqlFiles`
and reports its usual constant argument error. Keep large data out of these
files too. In measurements, about eight million characters of string text
used by one program exhausted the compiler's string space (`CS8103`).

## Error message producers and catalog carriers

The task uses generated ErrorMessages resources for file handling, statement parsing,
and compiled-schema output. Sql.Schema owns migration policy
and rendering diagnostics. The SDK forwards their codes and messages.

# Assimalign.Cohesion.Database.Sql.Schema.Migrations

Use this library to provision a SQL database from a C# declaration during engine startup.
It references the [SQL engine](../../Assimalign.Cohesion.Database.Sql/docs/OVERVIEW.md)
and the [portable schema library](../../Assimalign.Cohesion.Database.Sql.Schema/docs/OVERVIEW.md).
It needs no host or dependency injection container.

## Declare a database

Import the migrations namespace for the builder extensions. Declare the tables
of each schema together. The unnamed callback selects `dbo`.

```csharp
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

var builder = SqlDatabaseEngine.CreateBuilder("shop");
builder.AddDatabase("orders", database =>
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
        table.Constraint("FK_Notes_Orders").ForeignKey("OrderId").References("Sales", "Orders", "Id");
    }));
});
await using var engine = await builder.BuildAsync();
```

A reusable declaration from `SqlSchema.Create` works with
`database.Schema(schema)` or `builder.AddDatabase(schema)`. Use that declaration
on its own. With callbacks, `Schema`, `Domain` and `AllowDestructiveChanges` all
contribute to one document. The first call sets its position among the scripts.
Declaring a schema twice, including `dbo` with different casing, throws immediately.
For verification, set `database.Provisioning = SqlProvisioningMode.Verify`. Verification requires
the exact recorded document and completed receipts. It runs no statements.

## What startup does

The first Apply creates `dbo.__cohesion_schema` and the declared objects. Unrelated tables can
coexist. Startup refuses to adopt an existing object with a declared name. Subsequent builds
diff the last recorded document against the declaration. Matching hashes skip migration after
receipt reconciliation. Manual changes to managed objects can leave a matching record out of
sync with the live database. Reserve the history table, managed objects and `cs1.` script names
for this library.

Each transition occupies one position among the database's scripts. Each statement commits
independently. If one fails, correct the cause and restart with the same declaration to resume.
A changed target is refused until the interrupted transition finishes. Earlier databases in the
same build keep their commits.

Call `database.AllowDestructiveChanges()` on the desired declaration to opt into potentially
destructive changes, including returning to an older document that drops newer columns.
A required addition needs a non-null literal default. Domains belong to the database in which
they are declared. You can add, drop or replace a named primary key; each is a destructive
change. If the new key meets NULL or duplicate values, the table is left without a key until
you correct the data and restart. Planning rejects in-place domain redefinition
with `CS03105`.

A new named schema is created before its tables, even if empty. Dropping a
schema removes its declared tables and uses DROP SCHEMA with RESTRICT. The
supplier checks for unrecorded objects first. Moving a table between schemas
creates an empty table at the destination and drops the source. This loses
the rows and requires destructive opt-in.

Changing column declaration order alone records a new document without reordering rows.
New columns append. Fresh and upgraded databases can therefore have different physical
orders. `SELECT *` follows that order, as does positional `INSERT`. Specify
columns explicitly, as in
`INSERT INTO orders (Id, Note) VALUES (1, 'packed')`.

The canonical UTF-8 document limit is 1 MiB. One script can span many catalog
receipt records. The [design](DESIGN.md) describes preflight, the ordering rules,
diagnostics and the recovery cases.

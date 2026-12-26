# Assimalign.Cohesion.Database.Sql.Schema.Migrations

Use this library to provision a SQL database from a C# declaration during engine startup.
It references the [SQL engine](../../Assimalign.Cohesion.Database.Sql/docs/OVERVIEW.md)
and the [portable schema library](../../Assimalign.Cohesion.Database.Sql.Schema/docs/OVERVIEW.md).
It needs no host or dependency injection container.

## Declare a database

Import the migrations namespace for the builder extensions. Use one schema declaration
per database.

```csharp
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

var builder = SqlDatabaseEngine.CreateBuilder("shop");
builder.AddDatabase("orders", database =>
{
    database.Schema(schema =>
    {
        schema.Table<Order>("orders", table =>
        {
            table.Key(row => row.Id);
            table.Column(row => row.Note);
        });
    });
});
await using var engine = await builder.BuildAsync();

sealed record Order(int Id, string? Note);
```

A reusable declaration from `SqlSchema.Create` works with
`database.Schema(schema)` or `builder.AddDatabase(schema)`.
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

Call `schema.AllowDestructiveChanges()` on the desired declaration to opt into potentially
destructive changes, including returning to an older document that drops newer columns.
A required addition needs a non-null literal default. Domains belong to the database in which
they are declared. You can add, drop or replace a named primary key; each is a destructive
change. If the new key meets NULL or duplicate values, the table is left without a key until
you correct the data and restart. SQL cannot redefine an existing domain
in place or create principals or grants. Planning rejects these changes with `CS03105`,
even with destructive changes enabled, before any script runs in that database.

Changing column declaration order alone records a new document without reordering rows.
New columns append. Fresh and upgraded databases can therefore have different physical
orders. `SELECT *` follows that order, as does positional `INSERT`. Specify
columns explicitly, as in
`INSERT INTO orders (Id, Note) VALUES (1, 'packed')`.

The canonical UTF-8 document limit is 1 MiB. One script can span many catalog
receipt records. The [design](DESIGN.md) describes preflight, the ordering rules,
diagnostics and the recovery cases.

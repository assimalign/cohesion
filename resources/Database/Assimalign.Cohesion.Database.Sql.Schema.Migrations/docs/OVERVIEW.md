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

## Change log

Use `ChangeLog` when a migration needs SQL in a particular order. Start with a new
database. Choose either a change log or an automatic schema for that database.
The schema check and takeover of existing tables are not built yet.

In a Database SDK project using the default SQL model, save the first change in
`Changes/People.csql`.

```sql
CREATE TABLE People (Id INT PRIMARY KEY, GivenName TEXT, FamilyName TEXT);
```

Save the next change in `Changes/FullName.csql`. It keeps the names of people
already in the table when the new release starts.

```sql
ALTER TABLE People ADD COLUMN FullName TEXT;
UPDATE People SET FullName = GivenName || ' ' || FamilyName;
ALTER TABLE People DROP COLUMN GivenName;
ALTER TABLE People DROP COLUMN FamilyName;
```

The [Database SDK](../../../../sdks/Assimalign.Cohesion.Sdk.Database/Tasks/docs/OVERVIEW.md#sql-files)
checks the syntax and generates a string constant for each file. No project entry
is needed. Pass the constants to `Sql` and keep each ID even if you move the file.

```csharp
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

var builder = SqlDatabaseEngine.CreateBuilder("shop");
builder.Options.RootPath = "shop-data";
builder.AddDatabase("customers", database =>
{
    database.ChangeLog(log =>
    {
        log.ChangeSet("people").Sql(SqlFiles.Changes.People);
        log.ChangeSet("full-name")
            .Author("Ada")
            .Comment("Keep one name per customer.")
            .Sql(SqlFiles.Changes.FullName);
    });
});
await using var engine = await builder.BuildAsync();
```

The first start runs both changes. A database that already recorded `people` runs
only `full-name`. A later start with the same log reads the receipts and history
and runs nothing. Inspect the history with this query.

```sql
SELECT position, run, id, outcome, applied_at
FROM dbo.__cohesion_changes ORDER BY position;
```

- Give each change a unique ID ignoring case. Add new changes in the order they
  need to run. A change added in the middle runs even if a later one already ran.
- When work is pending, the whole log must run on an empty database first. Create
  everything it needs in the log. Application functions can run in rehearsal and
  again on the real database. Avoid external side effects.
- Leave completed SQL alone. A gap of spaces or comments between tokens counts
  as one space. Leading and trailing gaps and final semicolons do not count.
  Case and spaces inside quotes matter. For repeatable SQL such as
  `CREATE OR REPLACE VIEW`, append `.RunOnChange()` to the declaration.
  A changed checksum then runs the SQL again and adds a history row.
  The SQL must be able to run again. Rehearsal runs it twice in a row.
  `CREATE OR REPLACE VIEW` can only append columns. If a later edit drops,
  renames or reorders a column, use `DROP VIEW IF EXISTS V; CREATE VIEW V AS ...`.
- Statements commit separately. Scripts reject `BEGIN` and `COMMIT` today.
  If a build stops, correct the cause and restart with the exact original SQL and
  metadata. The interrupted change finishes first. Reserve `cl1.` script names
  and leave `dbo.__cohesion_changes` untouched.
- If a change set fails on existing data, it must finish before any release with
  a change log can start, including the previous release. `SqlScriptException`
  names the script and statement. Correct the data with a `Script(...)` declared
  before `ChangeLog` in the release that failed, and start it again in Apply mode.
  Take the script out afterwards, because it can fail on a new database. A program
  that declares the database without `ChangeLog` can also open it for the correction.
  If creating the log table was interrupted, starting in Apply mode finishes it too.
- An older program can start and leave newer changes in place as long as it
  brings no new change set. It skips reruns while the database has newer change sets
  that the program does not declare.
  If a release only edited the SQL and added no change set, the older program
  looks like a newer one and runs its own SQL again.
  Removing a change that first ran before another one still in the log stops
  the build. `Rollback` stores SQL for later use. `AllowRollback()` stops the
  build if any change would need undoing.
- Set `database.Provisioning = SqlProvisioningMode.Verify` to check an existing
  database without rehearsal or writes. Verify names pending changes (`CS03103`)
  and refuses interrupted work (`CS03202`).

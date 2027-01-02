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
instead of schema callbacks. With callbacks, `Schema`, `Domain` and
`AllowDestructiveChanges` contribute to one document. The first call sets the
position of an automatic migration. With a [change log](#change-log), the
document checks the result and the first `ChangeLog` call sets the position.
Declaring a schema twice, including `dbo` with different casing, throws immediately.
Set `database.Provisioning = SqlProvisioningMode.Verify` to check without
changing the database.

## Automatic migration

Without a log, Verify requires the exact recorded document and complete receipts.
The first Apply creates `dbo.__cohesion_changes`, `dbo.__cohesion_schema` and the declared objects. Unrelated tables can
coexist. Startup refuses to adopt an existing object with a declared name. Subsequent builds
diff the last recorded document against the declaration. Matching hashes skip migration after
receipt reconciliation. Manual changes to managed objects can leave a matching record out of
sync with the live database. Reserve both history tables, the managed objects
and script names starting with `cs1.` or `cl1.` for this library.

For each nonempty plan, a `Migrated` row in `dbo.__cohesion_changes` records
`schema:<revision>`, the SQL, its checksum and the document hash. A change in
column position alone gets no such row. The document INSERT comes last.
Planning still uses the documents in `dbo.__cohesion_schema`. Earlier revisions
need no matching change rows.

Each transition occupies one position among the database's scripts. Each statement commits
independently. If one fails, correct the cause and restart with the same declaration to resume.
A changed target is refused until the interrupted transition finishes. Earlier databases in the
same build keep their commits.

Call `database.AllowDestructiveChanges()` on the desired declaration to opt into potentially
destructive changes, including returning to an older document that drops newer columns.
A required column addition needs a non-null literal default. Domains belong to the database in which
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

Use `ChangeLog` when a migration needs SQL in a particular order. A new database
runs the whole log. An [existing database](#start-a-log-on-an-existing-database)
can pick up partway through it.

In a Database SDK project using the default SQL model, save the first change in
`Changes/People.csql`.

```sql
CREATE TABLE People (Id INT, GivenName TEXT, FamilyName TEXT, CONSTRAINT PK_People PRIMARY KEY (Id));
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

The first start on an empty database runs both changes. A database that already recorded `people` runs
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
  that opens the database without either a log or a schema can also make the correction.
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
  database without writes. Verify names pending changes (`CS03103`)
  and refuses interrupted work (`CS03202`).

## Check the result with a declaration

Add this declaration beside the log in the example above. Either order works.

```csharp
database.Schema(schema => schema.Table("People", table =>
{
    table.Column("Id").IntType().NotNull();
    table.Column("FullName").TextType();
    table.Constraint("PK_People").PrimaryKey("Id");
}));
```

The log supplies the SQL. `AllowDestructiveChanges` has no effect. Startup
runs the log in memory, then creates a temporary copy of the declaration in
the same database. It can use functions, enums and domains created by the log.
Startup compares the two catalogs. It checks named schemas, tables, columns,
keys, checks, foreign keys and actions, indexes and the domains you declare.
Names ignore case. In expressions only text inside single quotes is case
sensitive. Column position does not matter.

Give constraints names in the declaration. Startup can match a constraint by
definition if its name looks generated, even after a column or table rename.
This also applies to a name you chose yourself, such as `Unique_Email_1`.
A foreign key shows the target table and columns unless more than one table
in that schema has the same key name.

Views and identity settings are outside this check. You can omit generated,
array and spatial columns and the keys, checks and indexes that use them.
If you reuse a name, startup compares the definitions. A nonliteral default
counts only if you declare a default. The system views do not say which domain
or enum a column uses, its collation or what a function does. See the
[comparison rules](DESIGN.md#what-the-declaration-checks) for the full list.
A mismatch reports `CS03101` before any script runs on this database.

Apply checks whenever there is pending work and records a final `Checked` row
with the log checksum and document hash. With nothing pending, any complete
check for that pair skips rehearsal. Older and newer programs can each reuse
their own check. Reordering change sets changes the log checksum. Editing the
text of a SQL comment does not. Verify makes the same comparison without
recording it. This checks what the log produces. It cannot detect a manual
edit to a live table.

## Start a log on an existing database

1. Finish any interrupted automatic migration in Apply mode with the original
   program. Keep the existing history tables.
2. Write a first change set that creates what is already there. For example,
   if `People` still has `GivenName` and `FamilyName`, use the `people` change
   above, with the same column and key names as the existing table.
   All constraint names count during adoption, including names the engine
   generated. Later SQL can refer to them. Use the existing name, for example
   `CONSTRAINT PrimaryKey_T_Id_0 PRIMARY KEY (Id)`.
   Put rows the database already has in the same change set as their table.
   A separate INSERT change can run again and duplicate rows or fail on a key.
3. Append the `full-name` change. Keep a declaration alongside the log if you
   want to check the result. It describes the final table.
4. Start in Apply mode. After the usual rehearsal, startup runs the log again
   in memory. It looks at the empty starting point and the result after each
   change set. Only objects the log creates at some point count. Other tables
   stay in place. It checks all visible definitions, including view text,
   function signatures, enum labels, identity and generated expressions.
5. Startup takes the first matching point that includes every change with
   the exact, case-sensitive name of a completed application script. A `seed` change
   that only inserts people after `people` normally runs. If a completed
   `Script("seed", ...)` already did it, use that ID. The match must then
   include `seed`. Startup cannot tell from the rows themselves.
6. Check `dbo.__cohesion_changes`. One INSERT records the matching changes as
   `Adopted`. Their objects keep their owners. The remaining changes run with
   the usual engine permissions. With no match, `CS03204`
   describes the closest point and leaves the database alone.
7. Keep declaring the log on later starts. A program with only a schema stops
   with `CS03105` because its automatic history may be out of date.

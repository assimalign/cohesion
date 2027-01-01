# Assimalign.Cohesion.Database.Sql.Orm: design

## Design intent

Read and save the entities of an application in a SQL database that somebody else declared. Who knows Entity Framework
should find what they expect: a context, sets, `Include`, and one call that saves everything. Where this package is
different, this document says why.

The model has default names, so a client whose classes match the tables writes no names at all. A client whose classes
do not can replace every one of them except the columns of a join table.

## Where it sits

This package references the base and the client of its database. The model and the shipped schema do not reference each
other: they meet only in the database. An arrow means "references".

```mermaid
flowchart LR
    Client["Client application"] --> SqlOrm["Database.Sql.Orm (the client's model)"]
    SqlOrm --> Root["Orm (base)"]
    SqlOrm --> SqlClient["Database.Sql.Client"]
    Project["Database project"] --> Schema["Database.Sql.Schema (the shipped schema)"]
```

## Conventions

| What | Default name | Example | Replaced with |
| --- | --- | --- | --- |
| Schema | The default one of the database, `dbo` | `User` is `dbo.User` | `HasDefaultSchema(schema)` for all tables, `HasSchema(schema)` for one |
| Table | The class without its `Entity` suffix | `UserNotificationEntity` maps to `UserNotification` | `Table<T>(name, ...)` |
| Column | The property, with a value object's path joined | `Info.GivenName` maps to `InfoGivenName` | `Member(...).HasName(name)` |
| Column of a value object that has a second table to itself | The member | `Info.GivenName` maps to `GivenName` | `Member(...).HasName(name)` |
| Key column in a second table | The entity and the key property | `Id` of `UserEntity` maps to `UserId` | `SplitToTable(...).HasKey(column)` |
| Foreign key | The reference and the key property it refers to | `User` maps to `UserId` | `HasForeignKey(column)`, or `HasForeignKey<T>(column)` in a one-to-one relationship |
| Join table | Both entities, in alphabetical order | `PostTag` | `HasJoinTable(table)` |
| Columns of a join table | The property that leads to the entity, and its key property | `Post.Tags` maps to `TagsName` when a tag is keyed by its `Name` | |

`Column(member, sqlType)` also records the SQL type of a column.

## The model

### The model does not mirror the schema

The schema says how a database stores its data. The model says what one application reads and saves, so it belongs to the
client. The two meet only in the stored names, and the model does the mapping. A value object becomes columns, two
classes can share a table and one class can use two. A database project stands on its own: a warehouse may have no client
with a model, and another database may have several clients with different ones. A schema does not change to suit a model.
`ShippedSchemaTests` holds models of each shape against a compiled schema.

### A table is not an entity

`SqlOrmModel` has classes of their own for a table, a column and a foreign key, beside the entities and navigations that
[every database
has](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-neutral-model-and-a-model-of-its-own-for-each-database).

```mermaid
flowchart LR
    Model["SqlOrmModel"] --> Entity["SqlOrmEntity"]
    Model --> Table["SqlOrmTable"]
    Entity -->|"Tables"| Table
    Entity --> Navigation["SqlOrmNavigation"]
    Navigation -->|"JoinTable"| Table
    Navigation -->|"ForeignKey"| Key["SqlOrmForeignKey"]
    Table --> Key
    Table --> Column["SqlOrmColumn"]
    Key -->|"Column, TargetColumn"| Column
```

An arrow means "leads to".

- **Two classes can be the halves of one row**, and then they have the same `SqlOrmTable`. A class can also use several
  tables. Neither works when the entity is the table. So a table is an `IOrmStoreObject`, and an entity has one or more.
- **A relationship has two navigations and one foreign key.** Both lead to the same `SqlOrmForeignKey`. A many-to-many
  relationship has none, and both lead to the join table.
- **A column belongs to a table, and not to an entity.** Two classes in one row share the column of the key, and a join
  table has columns that no entity knows. `Member` says which value of an entity a column stores.

### A schema is part of the name of a table

`HasDefaultSchema` says where the tables of the model are, and `HasSchema` says it for one table. Two tables can have the
same name in different schemas.

- **Without a schema the statements have none**, and the database looks in `dbo`. `SqlOrmTable.Schema` is `null` then. The
  model still treats `User` and `dbo.User` as one table, and does not tell schemas apart by case, because the database
  does neither.
- **The default schema counts for every table**, wherever `ConfigureModel` sets it. A default for only the tables after the
  call would let the order of the declarations move a table.
- **What belongs to an entity follows it.** A second table is in the schema of the first one. A join table is in the schema
  of its two entities, and in the default schema when they are in different ones. `HasSchema` and `HasJoinTable` replace
  both.
- **A foreign key can lead to another schema**, and one save can write to several. They are still one database.

### A foreign key is named as Entity Framework names it

The name is the reference followed by the key property, `UserId`. A key property that already starts with the
name of the reference is the whole name: `Category` with the key `CategoryId` gives `CategoryId`. A reference
without a property has the name of the entity it leads to, and there Entity Framework keeps the suffix: `UserEntityId`,
and `UserId` here. The columns of a join table follow the same rule, and the table is the same from whichever class it
is declared.

- **It uses the name of the key property and not of its column.** Renaming the column `Id` to `user_id` leaves
  the default of a reference to it at `UserId`. Where the schema has another name, `HasForeignKey` says so.
- **A name that two references would share is refused**, and the message asks for `HasForeignKey`. Entity
  Framework numbers the second one, `UserId1`. A number does not say which reference it is, and the column has
  to exist in a schema that somebody else wrote.

### A stored property can be the foreign key

An entity may keep the key of a related entity as a property of its own, such as `AccountId` beside `Account`. Its
column is the foreign key then, whatever `HasName` calls it, and the model does not need to be told. It is found by its
name, where case does not matter. The first of these that exists and has the stored type of the key is the foreign key:

| Name | Example |
| --- | --- |
| The relationship and the key property | `AuthorUserId` beside `Author`, when the key is `UserId` |
| The relationship and `Id` | `AuthorId` beside `Author` |
| The key property alone, when it starts with the name of the relationship | `OrderNumber` beside `Order` |
| The related entity and its key property, or `Id` | `UserId` beside an `Author` that is a `UserEntity` |

On a side without a property the relationship has the name of the related entity, so an `OrderNumber` is found there
too.

Entity Framework has the same names except the third, and it keeps the suffix `Entity` in the last one. It also takes
the bare name of the other key, such as `Code`, when that property is part of the class's own key. Here
`HasForeignKey("Code")` says so.

- **One of the first three names with another type is refused**, unless a better one is there. A `string AuthorId`
  beside an `Author` whose key is a `Guid` is a mistake, and a second column would hide it.
- **The last name gives way**, because it does not say which relationship it means. It does not count when it has
  another type, when another relationship property has the name of the entity, when `HasForeignKey` gave the column to
  another reference, or when the property is the key of the many side, where it would allow one row for each user. The
  foreign key is a column of its own then, `AuthorId`.
- **`HasForeignKey` with the name of a stored property** means the column of that property. Any other name is the name
  of a column.
- **In a one-to-one relationship it takes the class as well**, as in Entity Framework. The name of a column does not say
  in which of the two tables it is.

A stored value that is in the column of a foreign key and cannot hold the key is refused, because one column would
then have two meanings. No name has to be wrong for that. A `CategoryEntity` with the key `CategoryId` and a list of
`Children`, but no property for the parent, would name its foreign key `CategoryId` too. When only the type of the
value is wrong, the message says so.

### Two classes can be the halves of one row

`Table` accepts a name that another entity uses when each row is an object of both. The usual case is a wide row whose
expensive columns are a second class. The two have a one-to-one relationship whose foreign key is the shared key column:
`HasForeignKey<AccountProfileEntity>("Id")`. The class in it is the one that [holds the
reference](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-side-holds-the-reference). A row can have
more than two of these parts.

Every column besides the key belongs to one of the classes. Entity Framework lets several of them have it, and then an
object of each could want another value in it.

**Rows of different kinds in one table are refused.** They need a column that says what each row is, and only [document
collections](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#every-class-has-a-place-of-its-own) have
that. A class that derives from another entity has a table of its own with all of its columns.

### A class can use several tables

`SplitToTable` names a second table of an entity and the values that are in it. An object is then one row in
each table, and its key is in all of them. No other database package has such a verb, because a node, a
document or an entry holds a whole object.

- **One call, and no callback for the second table.** Entity Framework has one, in which each property is listed
  by itself. Here the call selects the values, and a value object moves with everything it holds. Their names
  and SQL types are set where those of every other value are, with `Member` and `Column`.
- **A value object can have the table to itself.** Its columns are then named after its members alone, because
  the table says the rest. Several selections keep the property in front, because two of them can have
  members of the same name.
- **The key column of the second table is named as a foreign key to the first**, `UserId`. Entity Framework gives it the
  name that it has in the first table, and `HasKey("Id")` does that here.
- **A foreign key stays in the first table.** It belongs to the entity and not to a group of its values. A
  property that is the foreign key cannot move, and `Build` refuses it. Otherwise the model would put the
  foreign key in a table that does not have it.
- **No other class can use the second table.** Two objects with the same key would write one row, and removing one
  would take the values of the other.

### Indexes and constraints belong to the schema

The builder has no verb for an index, a default or a check. They create a database, and a query does not
need to know them.

## What the builder refuses

- A foreign key to an entity whose key is a relationship or has several columns.
- One column for two references of an entity, for two values of a table, or for a reference and a value that
  cannot hold it. A key with one column twice. SQL does not tell names apart by case, so neither does the check.
- Two classes in one table that are not the halves of one row. When they are one-to-one, the message says how to declare
  it.
- Halves of a row that have different key columns or that both use another column. Two halves whose keys refer to each
  other, because one of them has to come first.
- A second table that another class uses.
- A join table with the name of another join table, or of an entity's table with another key. A join table that
  would have one column twice, for example because both lists have the same name.
- `HasForeignKey` on a many-to-many relationship, and `HasJoinTable` on any other.
- `HasForeignKey` without a class in a one-to-one relationship between two classes, and with a class that cannot have
  the column.
- In `SplitToTable`: a value of the key, a property that is a foreign key, a value that is in a second table
  already, a table that the entity uses already, and a key column with the name of another column.
- A second table for an entity whose key holds a relationship.
- A value of a type that SQL does not have, such as `Uri`.
- Keys that are foreign keys to each other in a circle, because no row could be the first one.

## The context

### An abstract class, as in Entity Framework

`SqlOrmContext` is to this package what `DbContext` is to Entity Framework. The application derives from it, declares its
tables in `ConfigureModel`, and offers its sets as properties. The rest of the application asks for the derived class.

- **The sets are properties with a body.** Entity Framework finds the properties with a setter by reflection and fills
  them, which a trimmed application cannot do.
- **The model is built once for each class of context**, when it is first needed. So the declarations cannot depend on
  the object.
- **The base class only builds the model.** A context for documents declares collections and sends other requests. What
  else both do in the same way is [source that each package
  compiles](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#what-the-contexts-share-is-mostly-source).

### No factory, and no pool of contexts

Entity Framework has a factory for code that needs several contexts or runs queries side by side. It has a pool because
its context sets up services when it is created. Neither is needed here:

- **What is expensive is an open connection**, and `SqlClient` keeps those. One client serves the whole application, and
  every context gets it in the constructor.
- **A context is only a memory.** Creating one opens nothing and looks nothing up.
- **A query takes a connection while it runs, and gives it back.** Queries of one context can run at the same time, and a
  context that lives for long does not keep a connection from others.

Only a save needs the context for itself. While it runs, every other call on the context is refused, and a save is
refused while a query runs. Otherwise it could store half of a change.

### The context remembers what it loaded

- **A row is one object**, whichever query returns it.
- **An entity that is loaded again keeps its values**, because the application can have changed them. A list gets the
  new rows then, and keeps what the application put in or took out.
- **A save compares every entity with a copy of its stored values.** An entity that reports its own changes would need
  code in each property. The price is that a save looks at every loaded entity.
- **`FindAsync` answers as if everything was already saved.** It finds an added entity and no removed one, and asks the
  database only for what the context does not know.
- **`Update` is for an object from somewhere else**, such as one that was converted from the model in a request. It writes
  every value except those that the model does not have.

## Queries

### One statement for a query and everything it includes

Each relationship to load is a table expression, and the rows of all of them follow each other in one `UNION ALL`. The
context puts them together by their keys. The alternatives cost more:

- A join repeats every user for each notification, and multiplies two lists of the same user.
- A subquery for each user finds no index in this engine and reads the related table again every time. For a page of 50
  out of 1,000 users that took seconds instead of milliseconds.
- A statement for each relationship needs a round trip for each, because the engine takes one statement in a request.

`Any`, `Count` and the other functions of a related list are a grouped table, for the same reason. It is joined once for
each entity that has the list, and all functions of the list share it.

### The rows come first, and then what belongs to them

A page of 20 customers with the number of their orders needs the orders of these 20. So the statement finds the
customers first, and groups only their orders:

```sql
WITH r0 AS (SELECT t0.* FROM "Customer" AS t0 ORDER BY t0."Name" LIMIT @p0),
     r1 AS (SELECT DISTINCT t0."Id" AS k0 FROM r0 AS t0)
SELECT t0."Name", COALESCE(t1.c1, 0) FROM r0 AS t0
LEFT JOIN (SELECT t0."CustomerId" AS c0, COUNT(*) AS c1 FROM r1 AS r
           JOIN "Order" AS t0 ON t0."CustomerId" = r.k0 GROUP BY t0."CustomerId") AS t1 ON t1.c0 = t0."Id"
ORDER BY t0."Name"
```

- **A condition does the same as a page.** The statement has it twice then, for the keys and for the rows themselves.
  The engine keeps the result of each table expression in memory, and a condition can keep very many rows, so only their
  keys are in one.
- **It helps when the condition keeps few of the rows.** When it keeps all of them, the query takes [longer than without
  this step](#what-it-costs), and nothing tells the context which one it is.
- **A condition on a list comes last**, wherever the query has it. `c.Orders!.Any()` is evaluated for the customers that
  the other conditions keep.
- **Everything belongs to the same rows**, also when several of them have the same place in the order, because the
  statement finds a page once.
- **An order by a function of the list needs it for every row.** So does a condition on the list without another one.

### SQL evaluates an expression, or the query is refused

Nothing in a `Where` or an `OrderBy` is evaluated in memory, which would load more rows than the query asks for. The
exception says which part SQL cannot evaluate. In a `Select`, SQL provides the values, and C# makes the result from them:
it creates the objects, chooses between them, converts the values and writes them as texts. SQL has no objects, and only
some of the conversions of C#. So `(int)o.Total` works in a `Select`, and is refused in a `Where`.

What does not use the entity is evaluated before, and its result is sent as a parameter. No value ever becomes part of
the text of a statement.

A variable can also decide a choice, as in the optional filter `o.Status == (status ?? o.Status)`. Then only the part
that C# takes is translated. With a status, the query compares with this status, and SQL does not have to be able to
evaluate the other part.

### A condition finds what it would find in a list

The tests evaluate each condition in SQL and in C#, and compare the entities that both find.

- **SQL knows a third result besides true and false**, for a comparison with `null`. A condition gets the additional
  checks that make `!=`, `!` and a comparison of two missing values behave as in C#. `Contains` on a list in a column
  gets them as well, because a `null` among the items leaves its result open.
- **What cannot be made the same is refused.** `Math.Round` rounds a half to the even number in C# and away from zero in
  SQL, so it needs `MidpointRounding.AwayFromZero`. An enum that is stored by its name has no order. C# compares a
  `char` with a number by its code, and SQL has only the text, so a `char` cannot be compared with a stored number.
- **A missing related entity or value object counts as `null`**, and so does everything in it. C# would throw. Entity
  Framework does the same.
- **Texts are compared by their characters.** `Contains`, `StartsWith` and `==` do not depend on a culture, and only
  `StringComparison.Ordinal` and `OrdinalIgnoreCase` are accepted. An emoji is one character in SQL and two in C#, so
  `Length`, `IndexOf`, `Substring` and the order can differ for a text that has one.
- **A `char` can be a space.** A `CHAR` column loses the spaces at its end when it becomes a text, and such a `char`
  would be an empty one. So it is written as `RPAD(column, 1)`, which no index serves. Only `==` with a known value and
  `Contains` on a list of known values use the column itself.
- **Fractions are calculated with decimals**, also those of a `double`. `7 * 0.1` is `0.7` in SQL, and
  `0.7000000000000001` in C#. The average of whole numbers becomes a `double` at the end, as in C#.
- **Two `byte[]` are the same when their bytes are**, for `==` and for `SequenceEqual`. With `==`, C# asks whether both
  are one array.

### A list of keys uses the index

`ids.Contains(u.Id)` is a join with the list and not an `IN`. For several values this engine uses an index only in a join.
When the column does not come straight from the table of the query, the condition compares each row.

### Values are read strictly

A column may have another type than the property as long as nothing is lost, such as `INT` for a `long`. Otherwise the
query fails and names the property. The message has the type of the stored value and not the value, because messages end
up in logs.

- **A missing row in a second table is an object with empty values** there. When one of them is required, the query fails.
- **The second half of a row is there when it has a value.** A required property in it decides. Without one, any value
  does, and a half without a column of its own is never there.

## Saving

A save has these steps:

1. Compare all entities and their relationships with what is stored. New entities that they lead to are added.
2. Give the foreign keys the keys of the related entities.
3. Collect one change for each row. Entities that share a row share its change.
4. Order the changes so that the foreign keys and the unique values allow each one.
5. Send them between `BEGIN` and `COMMIT`. A single statement needs no transaction.
6. Take over what is stored now, also in the properties of the entities.

The entities stay as they are until the last step, so a failed save can be corrected and repeated.

### What is written

Only the changed columns of a loaded entity. Up to 500 new rows of a table are one `INSERT`, and more of them in one
statement did not make it faster. Any other change is a statement of its own.

An entity has a row in a second table only when it has a value there. The row comes and goes with the value.

### Both sides of a relationship can change it

Two entities can be connected through the reference, through the list, or through a property that is the foreign key.
What changed counts more than what stayed, and a changed reference counts more than the property for its key. Two sides
that name different entities are refused.

- **What leaves a relationship** loses its foreign key. If that is part of its key, as with the lines of an order, the
  entity is removed. If it is required, the save is refused. Entity Framework 6 had this rule. Entity Framework Core
  removes the entity in both cases, and nothing in the code says so.
- **A removed entity adds nothing.** A new product that only a removed line refers to is not stored, whether the line left
  its order or `Remove` named it.
- **A list that was not loaded cannot be compared.** A changed many-to-many list of an entity from `Update` is refused,
  because the save would not know which rows to delete.

### What depends on a removed entity is left to the database

The save deletes the row of the entity, its rows in second tables and join tables, and the other half of its row. For
everything else that refers to it, the `ON DELETE` of the foreign key decides. Entity Framework also removes the loaded
entities that need it, so its result depends on earlier queries.

### A conflict is tried again

When two transactions want the same rows, the engine refuses one of them. That happens without a mistake: a new
notification waits for a running change of its user, and fails afterwards. So the save repeats itself up to ten times.
What it writes does not depend on what it reads, so a repeated save stores the same. When eight contexts change the same
row without a pause, about every fortieth save fails after five attempts. After ten, all 400 succeed.

Without a version, the last save wins.

### A version is a part of the condition

```sql
UPDATE "User" SET "InfoSurname" = @p0, "Version" = @p1 WHERE "Id" = @p2 AND "Version" = @p3
```

[What a version is](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#a-version-is-a-number-that-the-save-writes)
does not depend on the database. In SQL there is this to know:

- **When no row changed, the save looks for the row**, to tell `Outdated` from `NotFound`. Otherwise a version costs no
  statement.
- **The version is in the table of the key.** An entity has a row in a second table only when it has a value there. A
  change in the second table raises the number in the first.
- **Two entities in one row have a version each.** A save that changes both compares both. When the entity that owns the
  row is removed, only its own version is compared.

### Which error says what

- **A failed save throws an `OrmException`**, so that an application does not need the error codes of the engine. The
  exception of the client is inside.
- **A connection that breaks during the last statement leaves the result open.** The changes may be stored or not, and the
  code is `OutcomeUnknown`. A cancellation at that moment leaves it open as well.
- **A mistake in the code is an `InvalidOperationException`** before anything is sent, such as a changed key.
- **A query throws the exception of the client.** There is nothing to correct in an entity when a query fails.

## What it costs

Measured on 2026-12-26 with NativeAOT and the engine in the same process, so without a network. Each number is a median.

| Work | With the client | With a context |
| --- | --- | --- |
| Find a row by its key | 0.09 ms | 0.14 ms |
| Insert a row | 0.08 ms | 0.15 ms |
| Find a row, change a column and save | | 0.41 ms |
| A page of 20 out of 3,000, with three conditions, a join and an order | 9.7 ms | 9.7 ms |
| Read 1,000 rows | 4.7 ms | 6.3 ms |
| Read 10,000 rows of three tables | 36 ms in three queries | 125 ms in one |

A context adds less than 0.1 ms to a small query, and that includes the translation. So translated queries are not kept.

What a query with related entities costs depends on the indexes. These are for 5,000 customers with 15,000 orders:

| Query | No index | An index on the foreign keys | And one on the order of the page |
| --- | --- | --- | --- |
| One customer, with the number of its orders | 7.6 ms | 0.6 ms | |
| A page of 20 customers by name, with the number of their orders | 15 ms | 7.8 ms | 0.8 ms |
| A page of 20 customers by name, with their orders and the lines of these | 21 ms | 13 ms | 3.2 ms |
| A page of 20 orders by total and id, with the name of the customer | 9.2 ms | 8.7 ms | 0.5 ms |
| All customers, with the number of their orders | 38 ms | 39 ms | |
| All customers by a condition that each of them meets, with the number of their orders | 55 ms | 69 ms | |

- **The schema should have an index on every foreign key**, and on the second column of a join table. The removal of a
  row needs it as well, because the engine looks for rows that refer to it.
- **A filter on a related entity needs an index on the column that it compares**, beside the one on the foreign key.
  `Where(o => o.Customer!.Name == name)` then reads that customer and its orders, and not every order.
- **A page should have an index for its order**, such as `("Total", "Id")`. Without one the engine reads and sorts all
  rows to find the first 20.
- **A condition that keeps every row is the expensive one**, as in the last line. The query finds the keys of the rows
  first, and then they exclude nothing. It takes about twice as long as without this step, and up to four times when the
  list has a condition of its own that few rows meet.
- **A statement has 64 MiB of memory**, which is the option `StatementMemoryBudget` of the engine. An `Include` that
  loads 20,000 customers with their 60,000 orders needs more, and the query fails. Pages of them do not.
- **A save compares about 1,000 entities in a millisecond.** With 10,000 loaded entities a single change takes 11 ms, so
  a long job should create a new context now and then.

## AOT posture

Nothing looks a member up at run time, and no code is generated then. The expressions of a query are read, and the few
that C# has to evaluate are interpreted. The interpreter has no spans, and C# makes one of an array for `Contains`,
`SequenceEqual`, `Max` and `Min`. So the context evaluates these four itself.

[`Assimalign.Cohesion.Database.Sql.Orm.AotSample`](../samples/Assimalign.Cohesion.Database.Sql.Orm.AotSample/Program.cs)
saves, queries and changes a small shop on the engine. `.github/workflows/resource-database.yml` publishes it with
NativeAOT, where every trim or AOT warning is an error, and runs it.

## Not here yet

- **Keys and defaults that the database generates.** A save does not read anything back, so the application sets them.
- **A transaction around several saves and queries.** Each save is a transaction of its own.
- **Functions of a whole query** other than `CountAsync` and `AnyAsync`, such as `Max`, and `join`, `group` and
  `Distinct`. They throw in the line that calls them.
- **A list in a `Select`.** Load it with `Include`, or select its count.
- **New rows that refer to each other in a circle**, such as a team and its first member. The save is refused. Two saves
  do it.
- **An `Include` of any size.** A statement may use 64 MiB of memory in the engine. One with 7 MiB of related rows
  worked, and one with 14 MiB failed with `CS05067`. The same rows worked as a query of their own.
- **The old foreign key of an entity that was not loaded.** When such an entity gets another reference and the row it
  referred to is removed in the same save, the database can refuse it with `StillReferenced`. Load the entity first.
- Other names for the columns of a join table. A class of its own with two references can name them.
- A foreign key of several columns.
- A foreign key in a second table. Map that table to a class of its own.
- Everything in the ["Not here yet" list of the base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).

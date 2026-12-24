# Assimalign.Cohesion.Database.Sql.Orm: design

## Design intent

Map classes to a SQL database that somebody else declared. The defaults are the names a schema has by
default, so a client whose classes match the tables writes no names at all. A client whose classes do not can
replace every one of them except the columns of a join table.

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
| Table | The class without its `Entity` suffix | `UserNotificationEntity` maps to `UserNotification` | `Table<T>(name, ...)` |
| Column | The property, with a value object's path joined | `Info.GivenName` maps to `InfoGivenName` | `Member(...).HasName(name)` |
| Column of a value object that has a second table to itself | The member | `Info.GivenName` maps to `GivenName` | `Member(...).HasName(name)` |
| Key column in a second table | The entity and the key property | `Id` of `UserEntity` maps to `UserId` | `SplitToTable(...).HasKey(column)` |
| Foreign key | The reference and the key property it refers to | `User` maps to `UserId` | `HasForeignKey(column)`, or `HasForeignKey<T>(column)` in a one-to-one relationship |
| Join table | Both entities, in alphabetical order | `PostTag` | `HasJoinTable(table)` |
| Columns of a join table | The property that leads to the entity, and its key property | `Post.Tags` maps to `TagsName` when a tag is keyed by its `Name` | |

`Column(member, sqlType)` also records the SQL type of a column.

## Decisions

### The defaults follow `SqlSchemaBuilder`

`SqlSchemaBuilder` names a table after its row class and a column after its member, and has no naming
policy. Snake case defaults, such as `user_notifications`, would match no table that a Cohesion schema
creates unless it names every one. Two tests hold the defaults against a compiled schema.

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

### Several classes can share a table

`Table` accepts a name that another entity uses. There are two reasons for that:

- **Each row is an object of one of the classes.** They need [a
  discriminator](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#several-classes-in-one-place-need-a-discriminator),
  which is a column of the table. A column that only one of them has is empty in the rows of the others.
- **Each row is an object of both.** The usual case is a wide row whose expensive columns are a second class. The two
  have a one-to-one relationship whose foreign key is the shared key column:
  `HasForeignKey<AccountProfileEntity>("Id")`. The class in it is the one that [holds the
  reference](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-side-holds-the-reference). It needs no discriminator.
  Each half can have derived classes, and those are told apart among themselves. Where both halves use one column for
  it, the second half can only have values that a class of the first half has.

Whatever the reason, it is one table. It has one key, so all classes have the same key columns, and a column has one
type. Two enums count as one type, because every enum is stored in the same way: an `InvoiceState State` and a
`PaymentState State` fit into one column. Two classes that derive from the same entity share a column when both have a
property of that name. Entity Framework gives each of them its own, and `HasName` does that here.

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
- **A derived class can have a second table for what it adds**, as in `car.SplitToTable("Car", c => c.Doors)`. The
  discriminator stays in the first table. When the base has a second table, each car has a row in that one as well.
- **The key column of the second table is named as a foreign key to the first**, `UserId`. Entity Framework gives it the
  name that it has in the first table, and `HasKey("Id")` does that here.
- **A foreign key stays in the first table.** It belongs to the entity and not to a group of its values. A
  property that is the foreign key cannot move, and `Build` refuses it. Otherwise the model would put the
  foreign key in a table that does not have it.
- **Other classes can use the second table too**, when each of them gives it the same key columns with `HasKey`. The
  message that asks for it says what it means: the same key is then the same row. For classes with the same first
  table that is safe, because no two of their objects have one key. For others it is not, and `Build` does not say so:
  two objects with the same key would write one row. When the table is the first one of another class, a query for
  that class finds these rows as well.

### Indexes and constraints belong to the schema

The builder has no verb for an index, a default or a check. They create a database, and a query does not
need to know them.

## What the builder refuses

- A foreign key to an entity whose key is a relationship or has several columns. A key with the discriminator in it has
  several.
- One column for two references of an entity, for two values of a table, or for a reference and a value that
  cannot hold it. A key with one column twice. SQL does not tell names apart by case, so neither does the check.
- Classes in one table that do not tell their rows apart. Two that are one-to-one and look like the halves of a row get
  the hint to name the foreign key.
- Classes in one table that have different key columns, or that give one column two types. This also goes for a second
  table.
- A discriminator that is the whole key or in a second table. One without a property in the column of a foreign key. A
  property can be both.
- A second half of a row whose discriminator value no class of the first half has, when both use one column.
- A join table with the name of another join table, or of an entity's table with another key. A join table that
  would have one column twice, for example because both lists have the same name.
- `HasForeignKey` on a many-to-many relationship, and `HasJoinTable` on any other.
- `HasForeignKey` without a class in a one-to-one relationship between two classes, and with a class that cannot have
  the column.
- In `SplitToTable`: a value of the key, a property that is a foreign key, a value that is in a second table
  already, a table that the entity uses already, and a key column with the name of another column.
- A second table for an entity whose key holds a relationship.

## What the engine asks of the queries

The contracts of the base were tried on the real engine with code that was thrown away (2026-12-22). Everything
worked. The next step has to know this:

- **An `Include` must not become a correlated subquery.** The engine uses no index for one and reads the related
  table again for every row. For a page of 50 out of 1,000 users that took seconds. One table expression for each
  relationship, in the same single statement, took milliseconds.
- **A save takes one request for each statement**, because the engine accepts one statement in a request. It is
  `BEGIN`, a statement for each table and kind of change, and `COMMIT`.
- **A save can fail although nothing is wrong with it.** Adding a notification to a user that somebody else is
  changing ends in `CS04005`, and works when it is tried again.
- **An `Include` can be too large for one statement.** One of 7 MiB worked and one of 14 MiB failed with `CS05067`,
  because a statement may use 64 MiB of memory. The same rows worked as a query of their own.

A table with several classes was tried in the same way (2026-12-23):

- **The discriminator belongs in every condition on the key.** `UPDATE ... WHERE Id = 2` wrote the address of an e-mail
  into the row of a text message, and nothing failed. With `AND Kind = @kind` it changed no row.
- **`IN` and `= ANY` on the discriminator alone read the whole table**, and `=` uses an index. In an `Include` the
  foreign key is in the condition as well, and then an index on that one is used.
- **A column that only one class has must allow `NULL` in the schema**, or have a default. Otherwise the rows of the
  other classes cannot be stored: `CS03024` names the column.
- **The count of the first table decides about the second.** Only the first has the discriminator, so a save may write
  to the second table only when the first one had the row.

## Not here yet

- Other names for the columns of a join table. A class of its own with two references can name them.
- A foreign key of several columns.
- A foreign key in a second table. Map that table to a class of its own.
- Whether every object has a row in a second table. The model does not say it, so a query will have to take a
  missing row for an empty one, or refuse it when one of its values is required.
- Whether the second half of a row is there. When all of its columns are empty, a query cannot tell it from a missing
  one, and a half without a column of its own is never there. A required property in it decides.
- Two values for one column. The halves of a row can share a column, and a property that is the foreign key can be the
  discriminator. A save has to refuse an object in which the two differ.
- Everything in the ["Not here yet" list of the base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).

A shipped schema cannot declare a key of several columns yet, although a model can use one: in
`SqlSchemaBuilder`, `PrimaryKey` takes one column.

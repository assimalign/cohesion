# Assimalign.Cohesion.Database.Documents.Orm: design

## Design intent

Read and save the entities of an application in a Documents database. An entity is a document, documents refer to each
other by id, and what belongs inside a document stays inside it.

An application should find the same context here as [for
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md). The tests of the queries and of the saves are one
source for every database with a context. This document says what is different, and why.

## Where it sits

This package references the base and the client of its database. An arrow means "references".

```mermaid
flowchart LR
    DocumentsOrm["Database.Documents.Orm (this package)"] --> Root["Orm (base)"]
    DocumentsOrm --> DocumentsClient["Database.Documents.Client"]
```

## Conventions

| What | Default name | Example | Replaced with |
| --- | --- | --- | --- |
| Collection | The class without its `Entity` suffix in camel case, as a regular plural | `UserNotificationEntity` maps to `userNotifications` | `Collection<T>(name, ...)` |
| Document id | The key as a text | The key `10` gives the id `"10"` | `HasKey(...)` |
| Field | Camel case, with a value object as a nested object | `Info.GivenName` maps to `info.givenName` | `Member(...).HasName(path)` |
| Reference | The reference in camel case, with `Id` | `User` maps to `userId` | `HasField(field)`, or `HasField<T>(field)` in a one-to-one relationship |
| Many-to-many | The property that declares it, in camel case | `Tags` maps to `tags` | `HasField(field)` |

`HasName` takes the whole path, so `HasName("info.first")` names a field inside `info`.

The plural follows the regular rules of English, and a name that ends in a single `s` is taken for one already.
`Person` becomes `persons` and `Status` stays `status`, so a class like these needs a name.

## The model

### A relationship refers, and a value object nests

A relationship is always a field with the key of another document. Data that belongs to one document,
and is read and written with it, is a value object or a list of value objects. The class says which of the
two it is, so the builder has no verb to embed a related entity.

### One side holds a many-to-many relationship

The document of the entity that declares the relationship holds an array of keys. Writing the keys on
both sides would need two writes to stay equal. The cost is that reading from the other side searches
the array, so declare the relationship on the entity it is usually read from.

### The id of a document is the key as a text

Several values are joined with a vertical bar, so the second line of order 10 has the id `10|2`. A backslash marks a bar
or a backslash that is inside a value. A reference holds the id of the related document.

- **A reference is a text also when the key is a number.** The engine joins documents by their id only, and an id is a
  text. OQL has no function that makes a text of a number.
- **The id counts, and not the fields of the key.** The document has these for conditions, for an order and for others
  who read it. The context writes them and takes the key from the id.
- **An id that no key has is an error**, such as `007` where the key is a number. Two documents would be one entity
  otherwise.

### A stored property can be the reference

An entity may keep the key of a related entity as a property of its own, such as `UserId` beside `User`. It is found by
its name and its type, [as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#a-stored-property-can-be-the-foreign-key), and the
document holds its field once, whatever `HasName` calls it. `HasField` with the name or the field of another stored
property makes that one the reference. In a one-to-one relationship it takes the class whose document has the field.

The keys of a many-to-many relationship are never found by name. `HasField` names the stored list that has them. It
needs elements of the type of the key, or of the type that key is stored as. No property can be the reference to an
entity whose key has several values.

### Several classes in one collection need a discriminator

When documents of several classes are in one collection, each class names the value that tells its documents apart, as
in `order.HasDiscriminator("type", "order")` (decided 2026-12-23). No other database package has this verb (decided
2026-12-24), so [every class has a place of its
own](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#every-class-has-a-place-of-its-own) there.

- **Each class has its own value on itself.** Entity Framework lists the values on the base class. Classes in one
  collection often have no base class in common.
- **The value has no default.** The database exists already. A value that is guessed from the name of the class would
  match nothing in it, and every query would come back empty without an error.
- **A forgotten one is refused.** Without it a query for orders would return customers as well.
- **A derived class is stored with its base**, unless it has a name of its own. It has the collection, the key, the
  names and the relationships of its base and declares only what it adds, so the base is declared first. A list of
  notifications can then hold e-mails and text messages. `BaseType` says so in the neutral model.
- **A derived class with a name of its own is an entity of its own.** A query for its base does not find it.
- **A property can hold the value.** The name can be that of a property or the one that was given to it with
  `HasName`, as for `HasField`, and the property keeps its stored name. Without such a property the value is a field
  beside the others with exactly this name. What is stored comes from the class of the object and never from the
  property, because a new object has not set it yet. A save sets the property as well.
- **Every statement asks for it**, also one that finds, changes or removes a document by its key. A document with a
  value that the model does not know, or with none, belongs to somebody else. A reference to one counts as `null`.
- **A key is unique in its collection**, and not in its class. An order 1 and a customer 1 cannot be in one collection.
  Where each class has numbers of its own, a property that holds the discriminator can be a part of the key, as in
  `HasKey(o => o.Type, o => o.Id)`.

## What the builder refuses

- Two values of one collection with the same field name, and a key with one field twice. Case counts.
- Two relationships of one entity that would use the same field. The message asks for `HasField`.
- A stored value in the field of a reference that cannot hold the key: it has another type, it is a list of another
  type, it is inside a value object, the key has several values, or it is itself the key that the reference leads to. A
  property that is named after the relationship is refused for its type also when `HasName` gave it another field.
- `HasField` without a class in a one-to-one relationship between two classes, and with a class that cannot have the
  field.
- A field that is also an object, such as `HasField("info")` beside a value object `Info`.
- Classes in one collection that do not tell their documents apart: one without a discriminator, two with the same
  value, or values with different names or types.
- A discriminator that is the whole key, that has another type than its property, or whose property only a derived class
  has. One without a property in the field of another value or of a reference. A property can be the reference as well,
  and then the two have one value.

Every relationship can be a field, so nothing else is refused beyond the checks of the base. Classes in one collection
can have a field of the same name with different types, because a document has no fixed columns.

## The context

`DocumentContext` has the members of `SqlContext`, and for the same reasons: it is [an abstract
class](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#an-abstract-class-as-in-entity-framework), it needs [no
factory and no pool](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#no-factory-and-no-pool-of-contexts)
because `DocumentClient` keeps the connections, and it [remembers what it
loaded](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#the-context-remembers-what-it-loaded). Most of the
code behind it is [source that the packages
share](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#what-the-contexts-share-is-source-and-not-a-base-class).

## Queries

### One request for a query and everything it includes

Each relationship to load is a `SELECT` of its own, and `UNION ALL` makes one request of all of them. Every result is an
array that starts with the number of its part. The context puts the documents together by their ids. This is the query
for the gold customers with their orders:

```sql
(SELECT RAW [0, META(t0).id, t0] FROM "customers" AS t0 WHERE t0."level" = @p0) UNION ALL
(SELECT RAW [1, t0."customerId", META(t0).id, t0] FROM "orders" AS t0
 WHERE t0."customerId" IN (SELECT RAW META(t0).id FROM "customers" AS t0 WHERE t0."level" = @p0))
```

- **Why not a row for each customer with an array of orders in it.** The engine would compare every customer with the
  orders of all of them. For 100 customers that took twice the time.
- **Why not a request for each relationship.** Each one takes a round trip, and somebody can change the data in between.

### Documents are joined by their id only

- **A reference is followed only when the query needs more than the id.** `o.Customer!.Id == id` compares the field of
  the order, so an index on it helps. `o.Customer!.Name == name` is a `LEFT JOIN`.
- **A related list is grouped once.** For `Count`, `Sum` and the other functions of `c.Orders`, the orders are grouped
  by their reference, and the groups lead to the customers. When each customer looked for its own group instead, the
  engine gave up at 5,000 customers (`CD05020`). All functions of the list share the groups.
- **`Any` and `All` need no groups.** The id of the customer is one of the references of the orders, or it is not:

  ```sql
  SELECT RAW [t0."name"] FROM "customers" AS t0
  WHERE META(t0).id IN (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0 WHERE t0."total" > @p0)
  ```

  The engine evaluates this list once for the statement, and finds each id by its hash. `DISTINCT` keeps the list small:
  it has one value for each customer, and not one for each order.
- **A known key is a condition on the id.** `WHERE META(t0).id = @p0` reads one document, and `IN @p0` only those of the
  list. The same ids find what belongs to them, so an `Include` does not read the customers a second time.

### The documents come first, and then what belongs to them

This works [as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#the-rows-come-first-and-then-what-belongs-to-them). A
page of 20 customers with the number of their orders finds the ids of these 20, and groups only the orders that refer to
one of them:

```sql
SELECT RAW [t0."name", COALESCE(g.a0, 0)] FROM (SELECT x.k AS k, MAX(x.a0) AS a0 FROM (
    (SELECT k AS k FROM (SELECT RAW META(t0).id FROM "customers" AS t0 ORDER BY t0."name" LIMIT @p0) AS k) UNION ALL
    (SELECT t0."customerId" AS k, COUNT(*) AS a0 FROM "orders" AS t0
     WHERE t0."customerId" IN (SELECT RAW META(t0).id FROM "customers" AS t0 ORDER BY t0."name" LIMIT @p0)
     GROUP BY t0."customerId")) AS x GROUP BY x.k) AS g
JOIN "customers" AS t0 ON META(t0).id = g.k ORDER BY t0."name"
```

**The ids are found twice**, because OQL has no name for a result. Both times they are the same ones: a statement reads
one state of the database, and the engine sorts documents with the same value by their ids. A condition stands in the
statement once more, for the documents themselves.

### What is missing counts as `null`

OQL tells a `null` from a field that is not there. The context does not: a condition finds both, and a save removes the
field instead of storing a `null`. An order takes them for the same as well. Only a property of the entity itself is
sorted as it is stored, so that [an index](#what-it-costs) can serve the order: a document with a stored `null` comes
after those without the field.

**A reference to a document that is gone counts as `null` too**, as nothing in the database prevents it. `o.Customer ==
null` looks for the document and not at the field. The key that the reference has can still be read, as in
`o.Customer!.Id`.

### OQL evaluates an expression, or the query is refused

The rules are [those of the context for
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#sql-evaluates-an-expression-or-the-query-is-refused), and
the tests evaluate the same conditions in C#, in SQL and in OQL. A document has fewer types, so some of them work in
another way:

- **A date is a text of a fixed width in UTC.** With a varying number of digits the order of the texts would not be the
  order of the dates. A `DateTime` without a time zone is taken for UTC, and all of them come back in UTC.
- **The parts of a date are calculated from its characters.** `o.PlacedAt.Year == 2026` reads every document, and
  `o.PlacedAt >= start && o.PlacedAt < end` can use an index.
- **Every number is a decimal.** An average, or the sum of several `double` values, can differ from the one in C# in the
  last digits. A `double` that does not fit is refused by the save. The database would round it, and store `1E-30` as
  `0`. A `float` is stored with the digits that it prints, so `0.1f` equals the `double` `0.1` in the database, and not
  in C#.
- **A number does not become a text.** A reference to a number therefore has no order: the text `10` comes before `9`.

### Values are read strictly

A field can hold anything. A value that the property cannot take without a loss fails the query. The message names the
property and the kind of the value, but not the value, because messages end up in logs.

**A required value that is not there fails the query as well.** The default of the type, such as `0`, is a value that
nobody stored, and the next save could write it. A document that is older than the property gets its value with an
`UPDATE ... WHERE t.level IS MISSING`, or the property allows `null`.

### A query for a base class returns its derived classes

Each document becomes an object of the class that its discriminator names. A query for a derived class asks for its
value alone. Conditions use the properties of the class that the query is for, and `is` is refused.

## Saving

A save finds, orders and repeats its changes [as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#saving). It writes the documents in another way.

### Many documents are one statement

New documents of a class are one `INSERT`. Documents of a class in which the same fields changed are one `MERGE`. All
values are in one parameter, an array with a row for each document:

```sql
INSERT INTO "customers" (KEY k, VALUE v) SELECT s[0] AS k, s[1] AS v FROM @p0 AS s

MERGE INTO "customers" AS t USING @p0 AS s ON META(t).id = s[0]
WHEN MATCHED THEN UPDATE SET t."name" = s[1], t."email" = MISSING
```

- **A statement has at most 1,000 documents and 4 MiB**, because the engine takes 16 MiB in a request.
- **The database says how many documents it changed.** When one is missing, the others are changed all the same. So the
  save compares the number, and takes everything back.
- **Several statements are a transaction**, between `BEGIN` and `COMMIT`. A single one needs none when it adds documents
  or changes only one.

### Only what changed is written

- **A field without a property stays as it is**, so several applications can share a document.
- **An object is written as a whole when it is new.** A document can have a `null` in its place, and the engine sets no
  field in a `null`. An object of an entity from `Update` is always written as a whole, because nobody knows what the
  document has.
- **A many-to-many list is changed, and not replaced.** The statement takes out and puts in the ids that this context
  changed, so what others added in the meantime stays. A property that holds the ids is a value like any other and is
  written as a whole.

### A unique index holds after every document

The engine checks it after each document that a statement writes, and not at the end. So a save removes documents first,
and adds new ones last. When a one-to-one reference passes from one entity to another, the save takes it out of the one
before it writes the other. Two entities can even exchange theirs. Any other unique value, such as an e-mail address,
needs a save in between.

### Nothing checks a reference

The engine has no foreign keys. It stores a reference to a document that does not exist, and removes a document that
others refer to. The context does not check it either:

- It would have to read every collection that can refer to the entity, also those that only another application knows.
- **What refers to a removed entity keeps its reference**, which counts as `null`. The loaded lists lose the entity.
- **New entities can refer to each other in a circle.** In SQL one of the rows has to be first.

### A conflict is tried again

One transaction writes at a time in the whole database, and the others wait. One that waited fails when the same
document changed since it began. The save repeats itself then, up to ten times. When eight contexts changed the same
customers without a pause, 13 of 400 saves failed after five attempts, and none after ten.

### A version is a part of the condition

```sql
MERGE INTO "users" AS t USING @p0 AS s ON META(t).id = s[0]
WHEN MATCHED THEN UPDATE SET t."info"."surname" = s[1], t."version" = s[2] WHERE t."version" = s[3]
```

[What a version is](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#a-version-is-a-number-that-the-save-writes)
does not depend on the database. When the statement changed too few documents, the save looks for them, to tell
`Outdated` from `NotFound`. Several classes in one collection share the version of their base.

The engine has a version of its own for each document, `META(t).version`. The context does not use it, because a save
would have to read the new one back. It would notice the changes of programs that do not count, which the number of the
ORM does not.

### Which error says what

| The answer of the engine | `Code` |
| --- | --- |
| A document has the id already, or the value of a unique index (`CD03012`, `CD03020`) | `AlreadyExists` |
| Fewer documents were changed or removed than the save has | `NotFound`, or `Outdated` when all of them are there |
| Another transaction changed the same document, at every attempt (`CD04102`) | `Conflict` |
| It refuses the connection or the statement, or cannot be reached | `Unavailable` |
| The connection broke during the last statement, or the commit was not confirmed (`CD06102`) | `OutcomeUnknown` |
| Anything else | `Unknown` |

A missing required value is `ValueMissing`, and it is found before anything is sent.

## What it costs

Measured on 2026-12-26 with NativeAOT and the engine in the same process, so without a network. Each number is a median.

| Work | With the client | With a context |
| --- | --- | --- |
| Find a document by its key | 0.03 ms with `GetAsync`, 0.10 ms in OQL | 0.15 ms |
| Insert a document | 0.07 ms with `PutAsync`, 0.10 ms in OQL | 0.21 ms |
| Find a document, change a field and save | | 0.47 ms |
| A page of 20 out of 3,000, with three conditions, a join and an order | 15 ms | 16 ms |
| Read 1,000 documents | 5.4 ms | 11 ms |
| Read 10,000 documents of three collections | 48 ms in three queries | 280 ms in one |

What a query with related entities costs depends on the indexes. These are for 5,000 customers with 15,000 orders:

| Query | No index | An index on the references | And one on the order of the page |
| --- | --- | --- | --- |
| One customer, with the number of its orders | 31 ms | 0.5 ms | |
| A page of 20 customers by name, with the number of their orders | 63 ms | 29 ms | 1.5 ms |
| A page of 20 customers by name, with their orders and the lines of these | 180 ms | 47 ms | 4.8 ms |
| A page of 20 orders by total and id, with the name of the customer | 41 ms | 42 ms | 0.8 ms |
| All customers, with the number of their orders | 220 ms | 220 ms | |
| All customers by a condition that each of them meets, with the number of their orders | 260 ms | 290 ms | |

- **The field of every reference should have an index**, and a discriminator too. The context creates no index.
- **A filter on a related entity needs an index on the field that it compares**, beside the one on the reference.
  `Where(o => o.Customer!.Name == name)` then reads that customer and its orders, and not every order.
- **A page needs an index that serves its order**, and that one has to contain every document. Without `INCLUDE MISSING`
  it leaves out the documents without a name, and the engine sorts all documents instead. For an order of two fields the
  index has to be unique, and both fields go in the same direction:

  ```sql
  CREATE INDEX byName ON customers (name INCLUDE MISSING)
  CREATE UNIQUE INDEX byTotal ON orders (total INCLUDE MISSING, id)
  ```

- **A result has to fit into the memory of a statement.** That is 64 MiB (`StatementMemoryBudget`), and the engine
  answers a larger one with `CD05018`. With documents of 55 bytes, a query for all of them worked for 100,000 and failed
  for 200,000. All customers with the number of their orders worked for 50,000 customers with 150,000 orders, and failed
  for twice as many. A page keeps only its own documents, so it works for any number of them. The first 20 of 600,000
  took 1 s without an index, and 0.9 ms with one.
- **A condition that keeps every document is the expensive one**, as in the last line. The query finds the ids first,
  and then they exclude nothing. It can take twice as long as without this step.
- **A save compares about 1,000 entities in a millisecond.** With 10,000 loaded entities a single change takes 12 ms, so
  a long job should create a new context now and then.

## AOT posture

As [in SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#aot-posture), nothing looks a member up at run
time, and no code is generated then.

[`Assimalign.Cohesion.Database.Documents.Orm.AotSample`](../samples/Assimalign.Cohesion.Database.Documents.Orm.AotSample/Program.cs)
saves, queries and changes a small shop on the engine. `.github/workflows/resource-database.yml` publishes it with
NativeAOT, where every trim or AOT warning is an error, and runs it.

## Not here yet

- **An enum that is stored by its name.** It is a number, and the builder has no verb for anything else.
- **A condition on the class**, as in `Where(n => n is EmailNotificationEntity)`.
- **The count of a list behind a reference, for thousands of documents**, as in `o.Customer!.Orders!.Count`. The engine
  compares each order with each group. 2,850 orders worked, and 7,350 failed with `CD05020`. It is the same for `Sum` and
  the other functions with a value. `Any` and `All` do not compare, and a page has few documents.
- A key of several values that the class keeps itself. The reference is always one field, `pupilId`. A `PupilSchool` and
  a `PupilNumber` beside `Pupil` are stored next to it, so the document holds the key twice. A value object `PupilId` is
  refused, because it would be the same field, unless `HasField` gives the reference another name. Leave them out of the
  class until then.
- What a context for SQL [cannot do either](../../Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#not-here-yet):
  keys that the database generates, a transaction around several saves, functions of a whole query such as `Max`, and a
  list in a `Select`.
- Everything in the ["Not here yet" list of the
  base](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#not-here-yet).

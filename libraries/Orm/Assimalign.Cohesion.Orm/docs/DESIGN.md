# Assimalign.Cohesion.Orm: design

## Design intent

One way to declare entities and relationships, one model that describes them, and a builder per database
that decides what they become. A relationship is a foreign key in SQL, an edge in Graph, a field in
Documents and part of a key in Key-Value. What these have in common lives here: which values an entity
stores, how a relationship is declared, the checks that make a model complete, and the contracts for
reading and saving. Everything a database names or refuses lives in that database's package.

## Family map

The packages of the family. An arrow means "references".

```mermaid
flowchart LR
    SqlOrm["Database.Sql.Orm"] --> Root["Orm (this package)"]
    GraphOrm["Database.Graph.Orm"] --> Root
    DocumentsOrm["Database.Documents.Orm"] --> Root
    KeyValueOrm["Database.KeyValuePair.Orm"] --> Root
    Root -->|"as an analyzer"| Generator["SourceGeneration.Orm"]
```

| Package | Role |
| --- | --- |
| `Assimalign.Cohesion.Orm` | The entity mark, the neutral model, the base classes of every model builder and context, and the contracts for sets and queries |
| `Assimalign.Cohesion.Database.Sql.Orm` | Tables, columns, foreign keys, join tables |
| `Assimalign.Cohesion.Database.Graph.Orm` | Nodes and edges |
| `Assimalign.Cohesion.Database.Documents.Orm` | Collections and reference fields |
| `Assimalign.Cohesion.Database.KeyValuePair.Orm` | Entries and nested keys |
| `Assimalign.Cohesion.SourceGeneration.Orm` | Describes the entity classes while they compile, and writes entities from models. This package carries it as an analyzer |

The database packages live in [`resources/Database/`](../../../../resources/Database/README.md), beside the clients they
call. No database package references another, and this package references none of them. Nothing references the
generator at run time.

## Decisions

### The model is not the schema

A schema ships with its database project and creates the database. A model belongs to a client and
describes how that client's classes map onto a database that exists (decided 2026-12-22). They are
allowed to differ, because a model is not always one to one: a value object spreads over columns, two classes
can be the halves of one row, and one class can use several tables. The alternative, one model builder that also
produces the schema, was dropped for that reason. The cost is that the two can drift apart, and nothing
checks that yet.

### One neutral model, and a model of its own for each database

`IOrmModel` has two layers, and the names of its interfaces tell them apart (decided 2026-12-30). The application layer
is the classes: which ones are stored, what they hold and how they relate. The data layer is what stores them.

| | Application layer | Data layer |
| --- | --- | --- |
| In the model | `Entities` and `Relationships` | `StoreObjects` |
| The whole | `IOrmEntity`, such as `UserEntity` | `IOrmStoreObject`, such as the table `User` |
| A part of it | `IOrmEntityMember`, such as `Info.Surname` | `IOrmStoreMember`, such as the column `InfoSurname` |
| Between two | `IOrmEntityNavigation`, such as `Notifications` | The model of the database has it, such as `SqlOrmForeignKey` |

The layers meet in two places: `StoreObjects` of an entity leads to what stores it, and `Member` of a column leads back
to the value in it. The application layer is the same in every database, also where one stores a class as a table and
another stores it as an edge.

The rest of the data layer is in a model of each database (decided 2026-12-29): `SqlOrmModel` has the tables,
`DocumentOrmModel` the collections, `GraphOrmModel` the nodes and edges, and `KeyValueOrmModel` the patterns of the
keys. `Model` of a context returns it.

- **An entity has one or more store objects** (decided 2026-12-30), because one class can use two tables. Only SQL has
  an entity with several. What is true of the whole class, such as its values, its key and its navigations, is in the
  entity, because each of two tables has only a part of it.
- **A navigation connects two entities, and says nothing about storage.** It is a member of its entity, because it can
  be a part of the key: the key of a `FollowsEntity` is its two navigations.
- **A foreign key is not a navigation**, because both directions of a relationship have the same one. It has no
  interface either. A foreign key, a join table, an edge and a field have nothing in common that code for every database
  could use.
- **`Type` in these interfaces is a C# type.** Entity Framework calls the class an entity type, and a table a store
  object. So a table is no type here either.
- **Each database writes its classes itself**, directly on these interfaces (decided 2026-12-30). They are in the types
  of the database: `Target` of a `SqlOrmNavigation` is a `SqlOrmEntity`. They show only what the database has: only
  Documents stores a class with its base, so only `DocumentOrmEntity` has a `BaseEntity`. A base class in this package
  would have to fit all four before their models have settled. The cost is that every model connects its entities with
  the same few lines.
- **The queries and saves use these objects.** What an application reads there is what happens, and not a second
  description that could differ. So only the builder creates them, and nothing changes them.
- **`ToString()` of a model** writes the same for a person to read.

The verbs belong to the database as well (`Table`, `Node`, `Edge`, `Collection`, `Entry`), and `WithOne` and
`WithMany` return a class of that database, so `HasForeignKey` on a Graph model does not compile. One builder
for every database could offer only what they all have, or verbs that mean nothing in some of them. The cost
is that one configuration cannot serve two databases, although the entity classes can.

### What every database repeats is in classes, and not in interfaces

`OrmModelBuilder` and `OrmEntityBuilder<TEntity, TRelationship>` depart from the repository's interface-first rule. A
database supplies a few verbs and names. The order of `Build`, the checks and the declarations are the same everywhere,
and an interface would leave every database to repeat them. The same is true of `OrmContext`, which builds the model
once. The classes of a model are the exception, for the reason above. Code for every database uses the interfaces:
`IOrmModel`, `IOrmContext` and those of the sets.

### The build describes an entity, and not reflection

A model builder has to know the properties of a class, and a query has to create objects of it. A class says that it is
an entity with `[OrmEntity]`, and the source generator writes its `IOrmEntity<TSelf>`: the values it stores, the names
of its relationships, and how an entity is created from its stored values, read and changed. The verbs accept only a
class that has it.

- **Why not reflection.** Trimming removes members that only reflection looks for, so an application that
  is compiled ahead of time would map a class with half of its properties. A class that cannot be stored
  would also fail when the application starts, and now it is a build error.
- **Why a mark, and not plain classes** (decided 2026-12-22). A generator could look for the classes in the
  calls of `Table`, `Node` and the others. It cannot see every call, for example one inside a generic
  method, and what it misses fails when the application runs. With the mark, a class that is not an entity
  does not compile: `CS0311` names `IOrmEntity<T>`.
- **The cost.** An entity class is `partial`, and the project that declares it runs the generator.

The interface has static members, because a description belongs to the class and not to one of its
objects. They are implemented explicitly, so an entity does not show them. How the values travel, and how a private
setter is reached, is in the [design of the
generator](../../../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/DESIGN.md#a-value-travels-as-an-object-in-the-type-that-is-stored).

### An entity is written by hand or from a model

An entity that is written by hand can derive from the model that a client sees, and adds the relationships. When the
model has the relationships itself, that class would repeat it, so `[assembly: OrmEntity(typeof(User))]` lets the
build write the whole `UserEntity` (decided 2026-12-23). A project can use both ways.

- **It is a class of its own.** The project with the models needs no reference to the ORM. An entity can also have
  what no client should see, in a `partial` class.
- **It converts both ways**: to the model for a response, and to the entity for `Add` and `Update`. The two casts are in
  `IOrmImplicitModelOperators<T, TEntity>`, so generic code can use them for every pair.
- **A relationship gets the property that leads back.** A notification stores the key of its user, and a query often
  starts there, so `UserNotificationEntity` has a `User`. The model has none, because a client would see a circle. The
  cast to the model leaves it out.
- **Only what is listed is an entity.** An `Order` with a `Customer` that nobody listed stores that customer as a
  value, in columns such as `CustomerName`. Nothing warns about it, because an address looks the same and is meant
  that way. When the forgotten class leads to an entity, it is a build error that names it.
- **An entity that derives from its model has no way back.** C# has no cast from a base class (`CS0553`), and
  `(UserEntity)user` compiles and throws. Such an entity is created by hand from the model.

### A value object is stored by its properties, and otherwise through its casts

What anybody can create from its public properties is stored by them: a `UserInfo` in two columns, a `UserId` in one. A
type like an `Email`, which checks its text and has no property to set, is stored as the type it casts to and from
(decided 2026-12-23).

- **The properties come first**, because a cast can lose something. A `Money` that casts to `decimal` would come back
  without its currency.
- **Explicit casts count as well.** They warn the reader of a line of code, and here the type itself says how it is
  stored.
- **For a type that is stored through its casts, one without the other is a build error**, and so are casts to several
  types when nothing says which one is meant. A type that is stored by its properties may have any casts.
- **There is no verb for a conversion**, unlike `HasConversion` in Entity Framework. The type knows how it converts, and
  the model says where the value goes.

### Every class has a place of its own

A place is a table, a collection, a node label or a key prefix. It holds the objects of one class, and a second class in
it is refused: a query for orders would return customers as well, because nothing tells them apart.

- **A derived class is an entity of its own.** It has the values of its base, and declares its own key and
  relationships. A query for the base does not find it.
- **An abstract class is not declared**, because it has no objects. Its concrete classes are.
- **Document collections are the exception** (decided 2026-12-24). They often hold documents of several shapes, so there
  [a discriminator tells the classes
  apart](../../../../resources/Database/Assimalign.Cohesion.Database.Documents.Orm/docs/DESIGN.md#several-classes-in-one-collection-need-a-discriminator).
  Entity Framework does the same for SQL and puts a class and everything that derives from it into one table by default.
  Here a list of notifications that holds e-mails and text messages is only possible with documents.
- **SQL can put two classes into one row**, which is not the same: [each row is an object of
  both](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#two-classes-can-be-the-halves-of-one-row).

A database says in the constructor of its builder whether it stores a derived class with its base. Then `BaseEntity`
says so in the neutral model.

### A relationship is a plain property

A property whose type is an entity, or a list of one, is a relationship. It belongs to the entity, and the
class that a client sees does not have it. It is `null` until a query loads it. A list that was loaded and has
nothing in it is empty.

- **Why no type of its own.** A type such as `OneToMany<T>` could throw when somebody reads a relationship
  that was not loaded. It was dropped (decided 2026-12-22): a plain property is what a .NET developer knows
  from Entity Framework, and `null` already says that nothing was loaded.
- **What is lost.** On a relationship to one entity, "there is none" and "it was not loaded" are both `null`.
- **A new object can start with a list**, as in `= []`. One that a query creates has `null` there until the
  relationship is loaded, because an empty list says that there is nothing.
- **It needs a setter**, which may be `private` or `init`. A query creates an entity first and fills its
  relationships afterwards, so a constructor parameter is not enough.

### Every relationship is declared, once

Every relationship property of a declared entity has to be part of exactly one relationship. Nothing is
discovered on its own. A forgotten relationship is an error at `Build` and not a gap that shows up in a
query, and one that is declared from both sides is an error as well. That includes two declarations that each leave
their other end open and fit together, because they would give the database two references. When they really are two,
one of them gets a name, such as that of its foreign key.

One of the two sides may have no property. The relationship still runs both ways: the model gives that side a
navigation of its own, named after the entity it leads to, and marks it with `IsShadow`.

### One side holds the reference

A database that keeps a reference on one side has to know which side that is. In a one-to-many relationship it is
the many side, and in a many-to-many relationship it is neither. In a one-to-one relationship it can be either of the
two, and `Build` goes through this list. The class with the better answer holds the reference:

1. The application names it, as in `HasForeignKey<ProfileEntity>("UserId")`.
2. The relationship is part of its key.
3. It stores a property that is named after its relationship, such as `AccountId` beside `Account`.
4. It stores a property that is named after the other entity, such as `UserId` beside an `Owner` that is a `UserEntity`.

When the key of the other entity has several values, the last two need a property for each of them. A lone `MemberId`
does not say which part of the key it is.

When both classes have the same answer, or neither has one, it is the class that `HasOne` leads to:
`user.HasOne(u => u.Profile)` stores the key of the user with the profile. Entity Framework goes by nearly the same
names and refuses a relationship that they do not decide. Here `HasOne` decides it, because what an entity has usually
refers back to it. In a relationship of a class with itself the list compares the two properties, such as `Husband`
and `Wife`, and when it does not decide, the one given to `HasOne` is the reference.

The names of these properties are in the
[design of the SQL package](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#a-stored-property-can-be-the-foreign-key).

### The key is found by its name

An entity needs a key, because nothing else can find it, change it or remove it. By default the key is the
property `Id`, and otherwise the name of the entity with `Id`, such as `UserId` for `UserEntity`. Case does
not matter, and a value object contributes each of its values. Entity Framework looks for `Id` as well, and otherwise
for the whole name of the class with `Id`, such as `UserEntityId`.

`HasKey` declares any other key, with one selector for each part. A relationship can be part of it when the entity
holds the reference, which is how a table between two others gets its key.

A database has the last word through `GetKey`. Graph takes the two ends of an edge that has no other key, and
Key-Value puts the parent in front of the key of an entry.

### Changes are saved together

`Add`, `Update` and `Remove` only note a change. `SaveChangesAsync` on the context stores what all of its sets
noted and what changed in the entities it loaded, together or not at all (decided 2026-12-22). Methods that
store one entity at a time would leave half of a change behind when the second one fails.

Two rules are those of Entity Framework. Without them, somebody who relies on them would lose data and see no
message:

- **`Add` takes the related entities along** that the context has neither loaded nor noted. An order is added with
  its lines.
- **A loaded entity needs no `Update`.** The save finds what changed in it. `Update` is for an object that came from
  somewhere else, and a relationship of it that is `null` and was not loaded stays as it is stored.

For an entity that comes from its model there is one more. **A value that the model does not have stays as it is
stored**, unless somebody set it. Otherwise every update that a client sends would clear it.

A save returns the number of entities, and afterwards nothing is noted. When it fails, nothing is stored and
everything stays noted, so it can be called again. When it is cancelled, or the connection breaks at its last step, the
changes may or may not be stored, because the database can finish without being able to say so.

How a save finds its changes is the same in every context, because they [share the source for
it](#what-the-contexts-share-is-mostly-source). The design of the [context for
SQL](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Orm/docs/DESIGN.md#saving) describes it: a
relationship can be changed on both sides, and what is taken out of a relationship that it needs is not removed
silently. The designs of the contexts for
[Documents](../../../../resources/Database/Assimalign.Cohesion.Database.Documents.Orm/docs/DESIGN.md#saving),
[Graph](../../../../resources/Database/Assimalign.Cohesion.Database.Graph.Orm/docs/DESIGN.md#saving) and
[Key-Value](../../../../resources/Database/Assimalign.Cohesion.Database.KeyValuePair.Orm/docs/DESIGN.md#saving) say what
is different without foreign keys.

### A version is a number that the save writes

Without a version the last save wins, as in Entity Framework. `HasVersion` names a property that counts the changes of
an entity, and a save compares it before it changes or removes the entity.

- **The ORM counts, and not the database.** A save only needs one more condition for it, so it works in every database
  in the same way, and reads nothing back. Documents and Key-Value have a number of their own for each document and
  entry, but SQL and Graph have none. The price is that every other program has to count as well.
- **What the property has is compared, and not what was loaded.** In Entity Framework,
  `user.Version = version` on a loaded entity changes nothing about the check. It compares with the version that was
  loaded a moment ago, unless the application also sets the original value of the property. Such a check finds nothing,
  and nothing says so.
- **A loaded entity with another number is refused without asking the database.** The save finds the changes by
  comparing with the loaded values, and a client that has seen another version did not start from these. When nothing
  else changed, there is nothing to save, and the property gets the loaded number back.
- **An entity that was converted from a model without the property is refused as well**, until the application sets the
  number. A check that is left out silently would be worse than none.
- **`Outdated` is neither `NotFound` nor `Conflict`.** An application can show its user what others changed, but not
  when the entity is gone. Saving again helps after a `Conflict`, and never after `Outdated`.
- **After `OutcomeUnknown`, saving again can end with `Outdated`**, because the first save can have stored its changes.
- **Only values and references of the entity count**, as in Entity Framework. Related lists do not, and neither do the
  pairs of a many-to-many relationship.
- **The model names the property, and not an attribute**, because it can be one of the application model.

It has to be a property of the entity itself, because a save sets it, and a part of a value object cannot be set alone.
It is stored as an `int` or a `long`. A class that is stored with its base has the version of the base.

### A set is an `IQueryable<T>`

The set of a database with a query language is an `IQueryable<T>` (decided 2026-12-29), so LINQ works on it as
everywhere else in .NET. Before, queries had a type of their own, with only those operators that a database can
evaluate.

- **What it costs is a check by the compiler.** `IQueryable<T>` has every operator of LINQ, also those that no database
  here can evaluate. One of them, such as `Distinct` or `GroupBy`, throws in the line that calls it, and the message has
  the query up to there. What a lambda has inside is checked when the query is sent.
- **Nothing falls back to memory.** What the database cannot evaluate is refused.
- **Nothing blocks.** The clients of the databases have only asynchronous calls. `ToList()`, `First()`, `Count()` and
  `foreach` throw, and the message names the calls to use instead. Those are extension methods for every
  `IQueryable<T>`, and reach the database through the provider of the query, an `IOrmQueryProvider`.
- **A set is not an `IAsyncEnumerable<T>` as well.** .NET has the whole of LINQ for both, so that `users.Where(...)`
  would be ambiguous and would not compile. `AsAsyncEnumerable()` gives the results one at a time, for `await foreach`.
  What follows it runs in memory, and the call says so.
- **The translators know nothing of it.** A query is a tree of calls. `EntityQueryProvider` reads it into a list of
  steps, and each database turns these into its own language.
- **A library that adds conditions or a page to an `IQueryable<T>` works with it**, as long as the database can evaluate
  what it adds. The application executes the query, because a library that does not know these extension methods blocks.

### A count leaves out what does not change it

`CountAsync` counts the results of the query as it stands, so a `Skip` or a `Take` in it counts too, as in LINQ. The
statement returns one number.

- **The order, the `Select` and the `Include` are left out**, and so are the joins that only they need. A page before a
  condition keeps its order, which says what the condition gets to see.
- **`AnyAsync` counts with one more `Take(1)`**, so a database can stop at the first result.
- **Neither takes a condition**, as they do in LINQ. `Where` already says it.
- **The number is an `int`**, as in LINQ. A larger one throws an `OverflowException`.

### What a set can do is in its interfaces

Not every database has a query language, and not every one that has can load relationships with the results. What
`Set<T>()` of a context returns says what its database can do (decided 2026-12-29):

```csharp
public interface IOrmEntitySet<T>                                                     // FindAsync, Add, Update, Remove
public interface IOrmQueryableEntitySet<T> : IOrmEntitySet<T>, IQueryable<T>          // LINQ
public interface IOrmNavigationEntitySet<T> : IOrmQueryableEntitySet<T>               // Include
public interface IOrmNavigationEntitySet<T, TProperty> : IOrmNavigationEntitySet<T>   // ThenInclude
```

SQL, Documents and Graph have sets that navigate. Key-Value has only the first one: it finds an entry by its key or by
the start of it, and a `Where` on anything else would read every entry. Its set has one method more, which reads an
entity with everything under its key. `IOrmContext.Set<T>()` returns the first one as well, for code that does not know
the database.

### `Include` can stand anywhere in a query

`Include` does not change which entities a query returns, so its place does not matter, as in Entity Framework. It is a
method of the set, and `Where` is one of LINQ and returns an `IQueryable<T>`. There `Include` is an extension method,
which asks the query for `IOrmNavigationEntitySet<T>`. Every query on such a set has that interface as long as its
results are the entities.

- **The price is that the extension shows up everywhere.** After a `Select` there is nothing to include into, and it
  throws in the line that calls it. The other way was to have `Where`, `OrderBy` and the others a second time, as
  methods of the set, only to return the set again.
- **`Include` and `ThenInclude` are those of Entity Framework**, with the filter of a list in the lambda.
- **The type of the results stays.** `ThenInclude` returns an `IOrmNavigationEntitySet<T, TNested>`, and `T` is still
  the entity of the query. The second type only says where the next `ThenInclude` goes on.
- **A list has one filter.** It is loaded once, also when several calls name it. Entity Framework accepts the same
  filter again. Here a second one is refused, so that nobody has to compare two filters to know what is loaded.
- **The filter knows only the items**, as in Entity Framework. They lead back to their entity where it is needed, as in
  `c.Orders!.Where(o => o.Note == o.Customer!.Name)`.
- **What the compiler lets through is refused early.** For the compiler the property is a list of .NET, with every
  operator that LINQ has for one. An operator that has no meaning there throws when `Include` is called, and not when
  the query is sent.
- **What `Include` returns is still a set**, so `FindAsync` is there as well. It looks among the results of the query,
  and loads what the query includes: `db.Users.Include(u => u.Notifications).FindAsync([id])`. On the set itself it
  returns an entity that the context knows without asking the database.

### What the contexts share is mostly source

Every context remembers its entities, compares them with what is stored, and settles a relationship that was changed on
both sides. None of that depends on the database. It is in `shared/Context` of this project, and the package of each
database compiles these files into its own assembly.

- **The base class has only what an application sees.** `OrmContext` builds the model once for each class of context. It
  has no type arguments, so the context of a database names its own types: it overrides `Model` with the type of its
  model, and gives its builder to the application in `ConfigureModel` (decided 2026-12-30).
- **Why the rest is not in it.** Everything behind a context would have to be public as well, because another assembly
  calls it, and no application needs it.
- **The classes are partial.** `EntityMap` knows the values of an entity, and the part in the package of a database knows
  their columns or fields. `UnitOfWork` decides when a read or a save may run, and the part in the package sends it. The
  compiler asks for what a database left out.
- **Queries are a module of their own.** `shared/Queries` has the provider for LINQ, the sets with `Include`, and what
  turns their lambdas into one statement. SQL, Graph and Documents link it. Key-Value has no queries and does not.
- **The meaning of a condition is shared, and its words are not.** `QueryTranslator` settles what C# means: how `null`
  compares, where a relationship leads, and what is evaluated before the query is sent. Each database has one table with
  its text for the operators and members of C#. What has no text there is refused.
- **What only a `SELECT` needs is a module of its own.** `shared/Select` writes the text of one and nests it, so that a
  query can go on with the rows of a page or a group. SQL and Documents link it. Graph is asked in another way, and says
  itself how its text continues after a page.
- **So are the values that are stored as text.** `shared/Texts` writes a date or a GUID as a text that sorts like the
  value, and binary data as Base64. Graph, Documents and Key-Value link it, because they have no types for these.
- **So is JSON.** `shared/Json` writes a value as a text, a number, `true` or `false`, or an array of these, and reads
  it back without loss. Documents and Key-Value link it.

## The neutral model

An entity describes what it holds in three lists:

| List | Holds |
| --- | --- |
| `Values` | The stored values in the order of the class. A value inside a value object is named by its path, such as `Info.GivenName` |
| `Key` | The parts of the key: items of `Values`, or navigations whose reference this entity holds |
| `Navigations` | Every direction in which a relationship leads away from the entity: the properties in class order, then those without a property |

`Version` is the item of `Values` that counts the changes, when there is one.

A database attaches its columns, fields and properties to the items of `Values`, because that list has exactly what the
class stores. `StoredType` of an item tells what is in the database: a `UserId` that wraps a `Guid` is stored as a
`Guid`.

`IOrmEntityNavigation` is one direction of a relationship, and `Inverse` is the other one. `IsOnDependent` tells
which of the two [holds the reference](#one-side-holds-the-reference).

An entity that is stored with its base has the objects of the base in these lists, and not copies of them. A database
that attaches a field to `Id` of a notification has attached it to `Id` of every kind of notification.

The neutral model has no store objects. `CreateModel` gets it, decides what stores the entities, and returns a model
with both layers.

## Which values are stored

- A public property is stored when a query can give it back: it has a setter, which may be private, or the
  constructor that the query calls has a parameter with its name and with its type or a type that this one implements. A
  computed property is not stored, and neither is a field.
- A query calls one constructor, so one has to take every value without a setter and nothing else. It may be private in
  this project. A class without such a constructor is a build error (`COHORM0011`).
- The members of a value object are stored under the path of the property that holds it, such as
  `Info.GivenName`. A value object with a single member is that member: a `UserId` that wraps a `Guid` has
  the path `Id`.
- A value object with casts is stored by its properties when anybody can create it from them: one public constructor
  takes nothing but its properties, and the others have a public setter. Otherwise it is one stored value of the type
  that it casts to and from. The answer is the same for a type of this project and for one of another.
- A value object without casts is stored by the properties that this project can give back. An abstract type or an
  interface is refused then.
- An enum, a collection and every type of .NET is one stored value. So is a type that another library puts into a
  `System` namespace, as `System.Ulid` of Cohesion. When it has casts, they say what it is stored as: a `FileSystemPath`
  is a string.
- A collection of single values is stored as an array of what its elements are stored as: a `List<UserId>` is a `Guid[]`.
- Properties keep the order of the class, with a base class first. A property that hides one of a base class is a build
  error, because one object would have two values under one name.
- An entity is never a value. A property that holds one, or a list of them, is a relationship. An array, a set, a
  dictionary or a collection class of entities is a build error, because a relationship is one entity or a list.
- The attributes of Entity Framework, such as `[Key]`, `[Column]` and `[NotMapped]`, are not read. What a class does
  not say by itself is said in the model builder.

Three things the build cannot see, so a property that depends on them is not stored:

- **A private setter or constructor in another project.** The compiler hides it from this project, so the
  property looks as if nothing could set it. An internal one is hidden as well, unless the other project names
  this one in `InternalsVisibleTo`. The build warns about a value (`COHORM0005`) and refuses a relationship
  (`COHORM0006`). An `init` setter works for both, and so does, for a value, a constructor parameter with the
  name and type of the property.
- **A type that is not there when the generator runs**, because another source generator writes it or because
  its assembly is not referenced. The build warns about it (`COHORM0007`), and refuses a listed model that has one
  (`COHORM0008`).
- **Members that another source generator writes in the same project.** Generators do not see each other's
  output, and nothing warns about these. MSBuild writes the SDK's `ValueType` items and the
  repository's `CohesionValueType` items before compilation, so the ORM generator sees both.

## How `Build` works

The steps run from top to bottom, and an arrow means "then".

```mermaid
flowchart TD
    Declare["Declare entities and relationships"] --> Ends["Find the entity at each end"]
    Ends --> Navigations["Put every relationship property into one relationship"]
    Navigations --> Sides["Decide which side holds each reference"]
    Sides --> Keys["Find the keys"]
    Keys --> Abstract["Check the abstract classes"]
    Abstract --> Neutral["The neutral model is complete"]
    Neutral --> Create["CreateModel: the names, conventions and refusals of the database"]
    Create --> Model["The IOrmModel of the database"]
```

The shared checks run first, so `CreateModel` can rely on a complete model. It fills in only the names that the
application left out, and it is the place where a database refuses what it cannot hold. The keys come after the
sides, because a key can only contain a reference that its entity holds. The key of one entity cannot ask for the key
of another, because that one may not be known yet. A key that leads back to its own entity is refused: nobody could
write it down. An abstract class has no objects of its own, so it is refused unless a concrete class is stored with it.

`Build` returns what `CreateModel` returned. A builder builds once. Every verb is refused afterwards, also on an object
that a verb returned earlier. A `Build` that failed can be completed and called again.

## Error model

What is wrong with a class is a build error. What is wrong with a model is an exception, because only
`Build` knows the whole model. What is wrong with the data shows up in a save.

| Error | When |
| --- | --- |
| `COHORM0001` to `COHORM0011`, while the project compiles | A class marked `[OrmEntity]` cannot be described, or a model gives no entity. Three of them are warnings about a value that would be lost. The generator's [overview](../../../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/OVERVIEW.md) lists them |
| `InvalidOperationException` | The declarations do not make a model, or a verb is called after `Build` |
| `ArgumentException` | A selector does not name a property of the entity, or a name is empty |
| `NotSupportedException` | A query has a call or an expression that its database cannot evaluate, or a call that would block |
| `OrmException` | The database did not store the changes. `Code` says why |

A wrong model is a mistake in the code of the application. Nobody catches it, so it has no exception type
of its own. The message names the class and the property and, where it is not obvious, says what to write.

A failed save is different, because an application reacts to it: it asks for another name when one is taken, or loads
the entity again. So it has a type, and `OrmErrorCode` names the reactions and not the errors of a database. An
application can handle them without a reference to the client of its database, whose own exception is inside. A failed
query keeps the exception of the client, because there is nothing to react to in the entities.

Where a database needs different names, as for two columns of one table, equal ones are refused. Beyond that, a stored
name is only checked for being present. The database decides what a valid name is.

## AOT posture

The family is safe to trim and to compile ahead of time. Nothing looks a member up at run time: the
generator writes down what an entity class holds, and a builder reads it through a static member of
`IOrmEntity<TSelf>`. Selectors such as `user => user.Id` are expression trees that are only read, never
compiled.

.NET itself makes one exception. An expression that compares or calculates with a `decimal` looks the operator up
when it is built, and trimming has removed it: `order => order.Total > 100` would throw, without a warning when
the application is published. `OrmModelBuilder` tells the trimmer to keep the operators.

One rule is for the application. A `Select` into a record with a constructor publishes without a warning. An
anonymous type or an object initializer in a `Select` gives the trim warning `IL2026`, and so does a `let`, because
the compiler makes an anonymous type of it. An array in a `Select` gives `IL3050`. This is so in every API that
takes an expression tree.

[`Assimalign.Cohesion.Orm.AotSample`](../samples/Assimalign.Cohesion.Orm.AotSample/Program.cs) guards the
family. `.github/workflows/library-orm.yml` publishes it with NativeAOT, where every trim or AOT warning is an
error, and runs it. The sample maps the same entities to SQL, Graph and Documents, a cart to Key-Value, and
notifications that were written from models to one document collection, and it compares the results. It also converts a
model to its entity and back. A database with a context has a sample of its own, which reads and saves for real.

## Adding a database

1. Derive a builder from `OrmModelBuilder`. Each verb creates an `OrmEntityBuilder<TEntity, TRelationship>`,
   which declares the entity, and hands it to the application. `TRelationship` is a class of the database
   with what follows `WithOne` and `WithMany`. It gets an action that records the name of the relationship and, for a
   verb such as `HasForeignKey<T>`, the class that holds the reference. Derive the entity builder as well when an
   entity needs verbs that the other databases do not have.
2. Write the entity, the navigation and the model as classes on `IOrmEntity`, `IOrmEntityNavigation` and `IOrmModel`,
   and what stores an entity and its values as classes on `IOrmStoreObject` and `IOrmStoreMember`. `CreateModel` creates
   this model from the neutral one, and everything after it uses the new objects. Only `GetName` needs the neutral ones,
   because the names were chosen for them. For an entity it returns the name of its place, and makes one with the
   convention of the database when the application chose none. For a value or a relationship it returns the chosen name
   or `null`. Check the names with `EnsureUniqueNames`, and every place with `EnsureOneEntity`. Override `GetKey` when
   the database has a say in the key. A database that can tell the classes in one place apart passes
   `storesDerivedWithBase` to the base constructor and checks the places itself. An entity that is stored with its base
   then has the place of the topmost one. A database that stores a reference beside the values links
   `shared/References`, which finds the stored property that is the reference.
3. Refuse there what the database cannot hold, with a message that says what to do.
4. Let `ToString()` write one line for each thing the database stores. The tests compare it.
5. For a context, derive a class from `OrmContext`. Override `Model` with the type of your model, declare
   `ConfigureModel` with your builder, and let `BuildModel` call it and build the model. Let `Set<T>()` return a set with
   the interface that fits the database. Link `shared/Context` and complete its partial classes in `src/Internal`. Link
   `shared/Queries` as well when the database has a query language, `shared/Select` when its queries are `SELECT`
   statements, `shared/Texts` when it has no types for dates and GUIDs, and `shared/Json` when it stores JSON. The texts
   of the errors come from the `ErrorMessages.resx` of the package.
6. Link `tests/Shared/*.cs` into the tests, so that the same entity classes are mapped to every database. For a context,
   link `tests/Shared/Shop/*.cs` as well, so that the same queries and saves run on every database, and
   `tests/Shared/Shop/Lists/*.cs` when it can store a list of values. The saves need a `SaveData` from the database, or
   only a `PersonData` when it has no queries. The test project names the generator with `CohesionAnalyzerReference`.
7. Map the entities of the AOT sample to it as well.

## Not here yet

- **More of LINQ:** `Max`, `Sum` and the other functions of a whole query, `join`, `group`, `Distinct`, `SelectMany` and
  `OfType`.
- **A second set in a query**, such as `db.Orders.Any(o => o.Total > c.Limit)` in a condition on customers. A condition
  reaches other entities through relationships.
- **An analyzer for LINQ.** A call that no database can evaluate, and one that blocks, throws when the application runs.
  It could be a build error.
- **A check of the model against the database.** A column that the schema renamed shows up at the first
  query.
- **Leaving a property out.** A property with a setter is always stored.
- **Filling a list that has only a getter**, such as `public List<Line> Lines { get; } = [];`. Entity Framework adds
  to such a list. Here a relationship needs a setter.
- **A derived class in a table of its own that a query for its base finds.** Entity Framework can join the two tables
  or read one after the other. Here such a class is an entity of its own.
- **The same model for several entities.** A model that is listed gives one entity.
- **The scalar types of a database.** They are read as value objects, so a property of the type `DatabaseVector`,
  `DatabaseGeography` or `DatabaseGeometry` is a build error (`COHORM0004`).

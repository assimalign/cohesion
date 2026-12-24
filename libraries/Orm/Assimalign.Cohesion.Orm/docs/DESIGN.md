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
| `Assimalign.Cohesion.Orm` | The entity mark, the neutral model, the base of every model builder, and the contracts for a context, its sets and its queries |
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
allowed to differ, because a model is not always one to one: a value object spreads over columns, several
classes can share a table, and one class can use several tables. The alternative, one model builder that also
produces the schema, was dropped for that reason. The cost is that the two can drift apart, and nothing
checks that yet.

### One neutral model, and a builder for each database

`IOrmModel` says which classes an application stores, what they hold and how they relate. It names no table,
no edge and no key template, so code that needs only the classes works with every database. The same
classes give the same neutral model in SQL and in Graph, also where one stores a class as a table and the
other stores it as an edge.

What a database adds is in a model of its own, which implements `IOrmModel` and is internal. The names it
stores under are not public, because only the queries of that database need them. `ToString()` of a built
model writes them for a person to read.

The verbs belong to the database as well (`Table`, `Node`, `Edge`, `Collection`, `Entry`), and `WithOne` and
`WithMany` return a class of that database, so `HasForeignKey` on a Graph model does not compile. One builder
for every database could offer only what they all have, or verbs that mean nothing in some of them. The cost
is that one configuration cannot serve two databases, although the entity classes can.

### The builders are classes, and not interfaces

`OrmModelBuilder` and `OrmEntityBuilder<TEntity, TRelationship>` depart from the repository's interface-first
rule. A database supplies a few verbs and names. The order of `Build`, the checks and the declarations are the
same everywhere, and an interface would leave every database to repeat them. The model, the context, the sets
and the queries are interfaces.

### The build describes an entity, and not reflection

A model builder has to know the properties of a class. A class says that it is an entity with `[OrmEntity]`,
and the source generator writes its `IOrmEntity<TSelf>`: the values it stores and the names of its
relationships. The verbs accept only a class that has it.

- **Why not reflection.** Trimming removes members that only reflection looks for, so an application that
  is compiled ahead of time would map a class with half of its properties. A class that cannot be stored
  would also fail when the application starts, and now it is a build error.
- **Why a mark, and not plain classes** (decided 2026-12-22). A generator could look for the classes in the
  calls of `Table`, `Node` and the others. It cannot see every call, for example one inside a generic
  method, and what it misses fails when the application runs. With the mark, a class that is not an entity
  does not compile: `CS0311` names `IOrmEntity<T>`.
- **The cost.** An entity class is `partial`, and the project that declares it runs the generator.

The interface has static members, because a description belongs to the class and not to one of its
objects. They are implemented explicitly, so an entity does not show them.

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

### Several classes in one place need a discriminator

A place is a table, a collection, a node label or a key prefix. When objects of several classes are in one, each class
names the value that tells its objects apart, as in `order.HasDiscriminator("type", "order")` (decided 2026-12-23).

- **Each class has its own value on itself.** Entity Framework lists the values on the base class. Classes in one
  collection often have no base class in common.
- **The value has no default.** The database exists already. A value that is guessed from the name of the class would
  match nothing in it, and every query would come back empty without an error.
- **A forgotten one is refused.** Without it a query for orders would return customers as well.
- **A derived class is stored with its base**, unless it has a name of its own. It has the place, the key, the names
  and the relationships of its base and declares only what it adds, so the base is declared first. A list of
  notifications can then hold e-mails and text messages. `BaseType` says so in the neutral model.
- **A derived class with a name of its own is an entity of its own.** A query for its base does not find it.
- **A property can hold the value.** The name can be that of a property or the one that was given to it with
  `HasName`, as for `HasForeignKey`, and the property keeps its stored name. Without such a property the database
  stores the value beside the others under exactly this name. What is stored comes from the class of the object and
  never from the property, because a new object has not set it yet.
- **A key is unique in its place**, and not in its class. An order 1 and a customer 1 cannot be in one collection. Where
  each class has numbers of its own, a property that holds the discriminator can be a part of the key, as in
  `HasKey(o => o.Type, o => o.Id)`.

### A relationship is a plain property

A property whose type is an entity, or a list of one, is a relationship. It belongs to the entity, and the
class that a client sees does not have it. It is `null` until a query loads it. A list that was loaded and has
nothing in it is empty.

- **Why no type of its own.** A type such as `OneToMany<T>` could throw when somebody reads a relationship
  that was not loaded. It was dropped (decided 2026-12-22): a plain property is what a .NET developer knows
  from Entity Framework, and `null` already says that nothing was loaded.
- **What is lost.** On a relationship to one entity, "there is none" and "it was not loaded" are both `null`.
- **A new object can start with a list**, as in `= []`. The queries will have to set it to `null` where they
  did not load it, because an empty list says that there is nothing.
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
everything stays noted, so it can be called again. When it is cancelled, the changes may or may not be stored,
because the database can finish before the cancellation reaches it.

### Our own LINQ, and not `IQueryable<T>`

`IOrmQuery<T>` has methods with the names that C# query syntax looks for, so `from`, `where`, `orderby` and
`select` bind to it like to any other LINQ (decided 2026-12-22).

- **Why not `IQueryable<T>`.** It has every operator of LINQ, and which of them a database cannot do shows up
  when the query runs. Here an operator that is missing does not compile. There is no `join` and no `group`
  so far.
- **It is not an `IAsyncEnumerable<T>` either.** .NET has the whole of LINQ for those. A `CountAsync` would
  compile, read every row and count them in memory. `AsAsyncEnumerable()` gives the results one at a time, for
  `await foreach`. What follows it runs in memory, and the call says so.
- **Nothing falls back to memory.** An expression that the database cannot evaluate is refused when the query is
  sent.
- **`Include` takes a nested query.** It can include further, and for a list it can also filter, order and limit
  what is loaded. Entity Framework has `ThenInclude` for the first part. Something that is not an entity does
  not compile as an `Include`.
- **One `Include` for one entity and for a list**, as in Entity Framework. The price is a compiler message: for a
  mistake in the nested query of a list it can say that `List<Order>` has no `Status`, although the query is
  about an `Order`.
- **The cost.** A library that works on an `IQueryable<T>`, such as the projections of HotChocolate, needs an
  adapter.

### A set is not always a query

`IOrmEntitySet<T>` finds an entity by its key and notes changes. `IOrmQuerySet<T>` is a query as well. They are
two interfaces because a Key-Value database has no query language: it finds an entry by its key or by the
start of it, and a `Where` on anything else would read every entry. `IOrmContext.Set<T>()` therefore returns the
smaller one, and the context class of a database with queries can return the larger one from a method of its
own.

## The neutral model

An entity describes what it holds in four lists:

| List | Holds |
| --- | --- |
| `Members` | The values in the order of the class. A value object is one member, and its type has members of its own |
| `Values` | The same values as one flat list. A value inside a value object is named by its path, such as `Info.GivenName` |
| `Key` | The parts of the key: items of `Values`, or navigations whose reference this entity holds |
| `Navigations` | Every direction in which a relationship leads away from the entity: the properties in class order, then those without a property |

A database attaches its columns, fields and properties to the items of `Values`, because that list has exactly what the
class stores. One more can come from the declaration: the discriminator that `GetDiscriminator` returns is not in the
list when no property holds it. `Members` is for code that builds or reads an object.

`IOrmEntityNavigation` is one direction of a relationship, and `Inverse` is the other one. `IsOnDependent` tells
which of the two [holds the reference](#one-side-holds-the-reference).

An entity that is stored with its base has the objects of the base in these lists, and not copies of them. A database
that attaches a column to `Id` of a notification has attached it to `Id` of every kind of notification.

Every type is one object in the model, however often it is used, and `Types` lists each of them once. A generic value
object counts twice when its type arguments differ only in whether they may be `null`, because its members differ
then. `StoredType` of a scalar tells what is in the database: a `UserId` that wraps a `Guid` is stored as a `Guid`.

## Which values are stored

- A public property is stored when a query can give it back: it has a setter, which may be private, or a
  constructor of its class has a parameter with its name and with its type or a type that this one implements. A
  computed property is not stored, and neither is a field.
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
  output, and nothing warns about these. The value types that a Cohesion project declares with
  `CohesionValueType` are written before the compiler starts, so they work.

## How `Build` works

The steps run from top to bottom, and an arrow means "then".

```mermaid
flowchart TD
    Declare["Declare entities and relationships"] --> Ends["Find the entity at each end"]
    Ends --> Navigations["Put every relationship property into one relationship"]
    Navigations --> Sides["Decide which side holds each reference"]
    Sides --> Keys["Find the keys"]
    Keys --> Discriminators["Check the abstract classes, and find where each discriminator is stored"]
    Discriminators --> Neutral["The neutral model is complete"]
    Neutral --> Create["CreateModel: the names, conventions and refusals of the database"]
    Create --> Model["The IOrmModel of the database"]
```

The shared checks run first, so `CreateModel` can rely on a complete model. It fills in only the names that the
application left out, and it is the place where a database refuses what it cannot hold. The keys come after the
sides, because a key can only contain a reference that its entity holds. The key of one entity cannot ask for the key
of another, because that one may not be known yet. A key that leads back to its own entity is refused: nobody could
write it down. The discriminators come after the keys, because none of them can be the whole key. An abstract class has
no objects of its own, so it needs another class that is stored with it.

`Build` returns what `CreateModel` returned, and from then on that is the `Model` of every type. A builder
builds once. Every verb is refused afterwards, also on an object that a verb returned earlier. A `Build` that
failed can be completed and called again.

## Error model

What is wrong with a class is a build error. What is wrong with a model is an exception, because only
`Build` knows the whole model.

| Error | When |
| --- | --- |
| `COHORM0001` to `COHORM0010`, while the project compiles | A class marked `[OrmEntity]` cannot be described, or a model gives no entity. Three of them are warnings about a value that would be lost. The generator's [overview](../../../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/OVERVIEW.md) lists them |
| `InvalidOperationException` | The declarations do not make a model, or a verb is called after `Build` |
| `ArgumentException` | A selector does not name a property of the entity, a name is empty, or the value of a discriminator is not a nonempty string, a whole number, a `bool` or an enum value |

A wrong model is a mistake in the code of the application. Nobody catches it, so it has no exception type
of its own. The message names the class and the property and, where it is not obvious, says what to write.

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
notifications that were written from models to all four, and it compares the results. It also converts a model to its
entity and back.

## Adding a database

1. Derive a builder from `OrmModelBuilder`. Each verb creates an `OrmEntityBuilder<TEntity, TRelationship>`,
   which declares the entity, and hands it to the application. `TRelationship` is a class of the database
   with what follows `WithOne` and `WithMany`. It gets an action that records the name of the relationship and, for a
   verb such as `HasForeignKey<T>`, the class that holds the reference. Derive the entity builder as well when an
   entity needs verbs that the other databases do not have.
2. In `CreateModel`, wrap the neutral model in an internal class that implements `IOrmModel`. For an entity `GetName`
   returns the name of its place, and makes one with the convention of the database when the application chose none. An
   entity that is stored with its base has the place of the topmost one. For a value or a relationship it returns the
   chosen name or `null`. Check the names with `EnsureUniqueNames`. Override `GetKey` when the database has a say in the
   key. `GetDiscriminator` returns the member that tells the objects of an entity apart, and the value it has for this
   entity. `EnsureDiscriminators` checks every place that several entities share.
   A database that stores a reference beside the values links `shared/References`, which finds the stored
   property that is the reference.
3. Refuse there what the database cannot hold, with a message that says what to do.
4. Let `ToString()` write one line for each thing the database stores. The tests compare it.
5. Link `tests/Shared/*.cs` into the tests, so that the same entity classes are mapped to every database.
   The test project names the generator with `CohesionAnalyzerReference`.
6. Map the entities of the AOT sample to it as well.

## Not here yet

- **Reading and saving.** Nothing implements `IOrmContext`, the sets or the queries. That step also has to
  describe how the values of an object are read and set, which adds members to `IOrmEntity<TSelf>`. All
  contracts were tried on the four real databases with code that was thrown away (2026-12-22). What it found
  for one database is in the design of that package. This concerns all of them:
  - **A key made of relationships.** An entity that was loaded without them has lost its key. The generated
    part of the class has to keep it.
  - **Removing a relationship to one entity.** `null` also says that it was not loaded. The context has to know
    what it loaded, so an application loads the relationship first and then sets it to `null`.
  - **A changed list of a loaded entity.** What a save does with an object that was added to the list, or taken
    out of it, is not decided. Entity Framework stores the new one, and for the other it clears the reference or
    deletes the object.
  - **An exception for a failed save** that names the entity and says why: it exists already, it is gone, or
    somebody else changed it. Until then an application would see the error of its database.
  - **What the model of an entity has.** `Update` leaves the other values as they are stored, so the build has to
    write down which of the values came from the model.
  - **The discriminator in every statement**, and not only in a query. A find, a change, a removal and a reference that
    leave it out can meet an object of another class with the same key. On three of the four databases one class
    changed the row of another without an error. A query asks for the values that the model knows, so an object with
    none or an unknown one is not returned.
- **More of LINQ:** `Count`, `Any`, `First`, `join` and `group`. The compiler refuses them today, and for some it
  names a method of another type that does not help.
- **A check of the model against the database.** A column that the schema renamed shows up at the first
  query.
- **A check that one constructor gives back every value.** A class with two constructors of which each takes half of the
  values is described by all of them, although no query could create it.
- **Leaving a property out.** A property with a setter is always stored.
- **Filling a list that has only a getter**, such as `public List<Line> Lines { get; } = [];`. Entity Framework adds
  to such a list. Here a relationship needs a setter.
- **A derived class in a table of its own that a query for its base finds.** Entity Framework can join the two tables
  or read one after the other. Here such a class is an entity of its own.
- **The same model for several entities.** A model that is listed gives one entity.
- **The scalar types of a database.** They are read as value objects, so a property of the type `DatabaseVector`,
  `DatabaseGeography` or `DatabaseGeometry` is a build error (`COHORM0004`).
- **A check on collections.** A collection is one stored value, whether the database can store it or not.

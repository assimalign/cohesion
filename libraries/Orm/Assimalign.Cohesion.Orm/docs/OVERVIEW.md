# Assimalign.Cohesion.Orm

## Summary

The shared base of the Cohesion ORM. It has three parts:

- **What an entity class is made of.** `[OrmEntity]` marks a class that a database stores, or names a model that
  the build writes the class from. The build also describes it: its values, and which of its properties lead to
  other entities.
- **One model in two layers.** `OrmModelBuilder` collects what an application declares, checks it, and describes it as
  an `IOrmModel`. The application layer is the classes, what they hold and how they relate. The data layer is what
  stores them. Each database has its own builder and its own model, which bring its tables, nodes, collections or keys.
- **The contracts to work with the data.** `IOrmContext` saves everything together, and `IOrmEntitySet<T>` is a set of
  entities. The set of a database with a query language is an `IQueryable<T>` as well. The packages of the databases
  implement them.

An application references the package of its database, such as `Assimalign.Cohesion.Database.Sql.Orm`.

## Entities

An entity is what the database stores, and a model is what a client of the application sees. There are two ways to
declare an entity, and a project can use both.

### Written by hand

This is for a model that says nothing about relationships. The entity is a `partial` class marked `[OrmEntity]`,
and here it derives from the model and adds them:

```csharp
public readonly record struct UserId(Guid Value);

public sealed record UserInfo(string? GivenName, string? Surname);

// What a client sees.
public class User
{
    public UserId Id { get; set; }

    public UserInfo? Info { get; set; }
}

// What the database stores. The relationships are declared here and nowhere else.
[OrmEntity]
public sealed partial class UserEntity : User
{
    public List<UserNotificationEntity>? Notifications { get; set; }
}

[OrmEntity]
public sealed partial class UserNotificationEntity
{
    public Guid Id { get; set; }

    public string? Message { get; set; }

    public UserEntity? User { get; set; }
}
```

A property whose type is an entity, or a list of one, is a relationship. A list that is `null` was not loaded, and
one that was loaded and has nothing in it is empty, so a missing include is not mistaken for a user without
notifications. A single related entity that is `null` was not loaded, or there is none.

The build writes the other part of an entity class: which values it stores, which of its properties are
relationships, and how an entity is created from its values. A class that cannot be stored is a build error, and so is a
model builder that is given a class without the mark. Nothing reads a class with reflection, so an application can be
trimmed or compiled ahead of time.

Stored is every public property that a query can give back, through a setter or through a constructor parameter of its
name. One that has neither is left out, and so is a field. A property with a setter cannot be left out yet, and the
attributes of Entity Framework, such as `[Key]`, `[Column]` and `[NotMapped]`, are not read. An enum, a collection and
every type of .NET is one stored value. A database that cannot store such a type refuses it when the model is built.

### Written from a model

A model can also say itself how it relates to others:

```csharp
// Project Shop.Core
public class Customer
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public List<Order>? Orders { get; set; }
}

public class Order
{
    public Guid Id { get; set; }

    public decimal Total { get; set; }
}
```

Then one line for each model is enough, in the project that stores them:

```csharp
// Project Shop.Database
[assembly: OrmEntity(typeof(Customer))]
[assembly: OrmEntity(typeof(Order))]
```

The build writes `CustomerEntity` and `OrderEntity` into the root namespace of that project. They have the values of
the models. `Orders` is a list of `OrderEntity`, and `OrderEntity` has a property `Customer` that leads back.

**List every model that another one leads to.** One that is not listed is stored as a value, and nothing warns about
it. Without the second line, all orders of a customer would be one value in a column `Orders`.

Both classes convert to their model and back, so a request can be stored and a result can be sent as it is:

```csharp
db.Customers.Add(customer);

Customer? found = await db.Customers.FindAsync([id]);

List<Customer> all = [.. await db.Customers.ToListAsync()];
```

The brackets convert a list element by element. `Cast<Customer>()` of LINQ compiles and throws, because it does not
know these casts.

- **A list on one side only is one-to-many**, as here. For many-to-many declare the other list in a `partial` class, as
  in `public partial class TagEntity { public List<PostEntity>? Posts { get; set; } }`. A list of the class itself, such
  as `Category.Children`, gets no property that leads back, so declare its `Parent` there.
- **A list that was not loaded is `null`**, so the model declares it as `List<Order>?`. One that does not allow `null`,
  as in `List<Order> Orders { get; set; } = [];`, arrives as an empty list then. Coming back, it says that there are no
  orders.
- **An entity takes over neither the initial values of its model nor `required`.** Where the model starts with
  `Id = Guid.NewGuid()`, `new CustomerEntity()` has an empty `Id`. Create the model and convert it, or declare the
  property with its value in a `partial` class.

What the build should do differently is declared in a `partial` class of that name, in any namespace. A property or a
cast that is there is not written again:

```csharp
public partial class OrderEntity
{
    public DateTimeOffset? CheckedAt { get; set; }

    [return: NotNullIfNotNull(nameof(entity))]
    public static implicit operator Order?(OrderEntity? entity)
        => entity is null ? null : new Order { Id = entity.Id, Total = decimal.Round(entity.Total, 2) };
}
```

This is the form of the generated casts, which return `null` for `null`. The shorter `operator Order(OrderEntity entity)`
works as well. It throws when `FindAsync` finds nothing, so the compiler warns where the entity can be `null`.

A cast fills in what the model has. `Update` leaves the rest as it is stored, here `CheckedAt`. After a cast to the entity
that you wrote yourself it stores everything, because only you know what that cast sets. The build warns about a
property that a generated cast cannot set, because its value would be lost.

A mark on the class gives the entity any other name:

```csharp
[OrmEntity(typeof(Address))]
public partial class DeliveryAddressEntity;
```

### Value objects

A value object is stored by its properties: `UserInfo` in two columns and `UserId` in one. A type that nobody can
create from its properties is stored through its casts, if it has them in both directions. This one is a string in the
database:

```csharp
public readonly struct Email
{
    private readonly string _text;

    private Email(string text) => _text = text;

    public static implicit operator string(Email email) => email._text;

    public static implicit operator Email(string text) => new(text.Trim());
}
```

## The model

Every database has a builder with verbs of its own. This is the one for SQL:

```csharp
SqlModelBuilder model = new();

model.Table<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
model.Table<UserNotificationEntity>();

IOrmModel built = model.Build();
```

A relationship is declared once, from one of its two sides, and names the property at the other end.

`Build` checks the declarations and returns the model. The key of an entity is its `Id` unless `HasKey`
says otherwise, with one selector for each part, as in `line.HasKey(l => l.Order, l => l.Number)`.
`built.ToString()` writes what the database stores, here one line for each table:

```
User (Id, InfoGivenName, InfoSurname) key (Id)
UserNotification (Id, Message, UserId -> User) key (Id)
```

`IOrmModel` keeps two layers apart. `Entities` and `Relationships` are the application layer: the classes, their values,
their keys and how they relate. `StoreObjects` is the data layer: each table, collection, node, edge or entry, with its
members. An entity leads to one or more of them, and a column leads back to the value that it stores:

```csharp
foreach (IOrmEntity entity in built.Entities)
{
    foreach (IOrmStoreObject table in entity.StoreObjects)
    {
        foreach (IOrmStoreMember column in table.Members)
        {
            Console.WriteLine($"{entity.Name}.{column.Member?.Name} is stored in {table.Name}.{column.Name}");
        }
    }
}
```

```
User.Id is stored in User.Id
User.Info.GivenName is stored in User.InfoGivenName
User.Info.Surname is stored in User.InfoSurname
UserNotification.Id is stored in UserNotification.Id
UserNotification.Message is stored in UserNotification.Message
UserNotification.User is stored in UserNotification.UserId
```

This works with the model of every database. The `Model` of a context has the rest too, in the terms of its database: a
`SqlOrmModel` has [tables, columns and foreign
keys](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#the-model).

### Derived classes

Every class has a place of its own: a table, a node label or a key prefix. A class that derives from another entity is
stored there with all the values of its base, and it needs its own key and relationships in the model.

Document collections are different, because one collection can hold several classes. The [documents
package](../../../../resources/Database/Assimalign.Cohesion.Database.Documents.Orm/docs/OVERVIEW.md#several-classes-in-one-collection)
has an example.

## Reading and saving

An application derives a context from the class of its database, and creates one for each unit of work:

- [`SqlOrmContext`](../../../../resources/Database/Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#a-context)
- [`GraphOrmContext`](../../../../resources/Database/Assimalign.Cohesion.Database.Graph.Orm/docs/OVERVIEW.md#a-context)
- [`DocumentOrmContext`](../../../../resources/Database/Assimalign.Cohesion.Database.Documents.Orm/docs/OVERVIEW.md#a-context)
- [`KeyValueOrmContext`](../../../../resources/Database/Assimalign.Cohesion.Database.KeyValuePair.Orm/docs/OVERVIEW.md#a-context),
  which finds entities by their keys and has no queries

```csharp
// Users and Notifications are sets of the application's own context.
UserEntity? user = await db.Users
    .Where(u => u.Id == id)
    .Include(u => u.Notifications)
    .FirstOrDefaultAsync();

db.Notifications.Add(new UserNotificationEntity { Id = Guid.NewGuid(), Message = "Welcome", User = user });
await db.SaveChangesAsync();
```

The model of a context is built once, when the first context of its class is used. An application that asks for it when
it starts finds a mistake in the model there, and not in its first request:

```csharp
_ = new UserContext(client).Model;
```

A set is an `IQueryable<T>`, so the query syntax of C# works as well:

```csharp
var query = from u in db.Users
            where u.Info!.Surname == surname
            orderby u.Info!.GivenName
            select new UserRow(u.Id, u.Info!.GivenName);

List<UserRow> rows = await query.ToListAsync();
```

The databases evaluate `Where`, `OrderBy`, `ThenBy` and their descending forms, `Skip`, `Take` and `Select`. Every other
call of LINQ throws a `NotSupportedException` in the line that makes it, and nothing is evaluated in memory instead. A
query reaches other entities through relationships, as in `u.Notifications!.Any()`. It cannot use a second set, as in
`db.Notifications.Any(n => n.User == u)`.

A query is sent by `ToListAsync` or `FirstOrDefaultAsync`, or one result at a time by `await foreach` over
`AsAsyncEnumerable()`. `CountAsync` returns only the number of results, and `AnyAsync` whether there is one. These are
extension methods of `Assimalign.Cohesion.Orm`. `ToList`, `Count`, `foreach` and everything else that would block the
thread until the database answers throws:

```csharp
IQueryable<UserEntity> found = db.Users.Where(u => u.Info!.Surname == surname).OrderBy(u => u.Info!.GivenName);

int total = await found.CountAsync();
List<UserEntity> page = await found.Skip(40).Take(20).ToListAsync();
```

`Add`, `Update` and `Remove` only note a change, and `SaveChangesAsync` stores everything together, or nothing. As in
Entity Framework, `Add` takes along the related entities that are new, and an entity that was loaded needs no
`Update`. A save that fails throws an `OrmException` with a `Code`, such as `AlreadyExists` or `StillReferenced`.

### Related entities

`Include` names a relationship to load with the results, and `ThenInclude` goes on from the entities that it loaded. For
a list, the lambda can also say which of them to load:

```csharp
// A notification with its user, and with the five newest notifications of this user.
UserNotificationEntity? notification = await db.Notifications
    .Where(n => n.Id == id)
    .Include(n => n.User)
    .ThenInclude(u => u.Notifications!.OrderByDescending(other => other.Id).Take(5))
    .FirstOrDefaultAsync();
```

- **The lambda of a list can use** `Where`, `OrderBy`, `ThenBy` and their descending forms, `Skip` and `Take`. Any other
  call throws an `ArgumentException`, and so does a filter that uses the entity with the list.
- **A path is one `Include`.** `Include(n => n.User!.Notifications)` loads the user and the notifications.
- **Every `Include` starts at the entity of the query.** To load two relationships below the same list, name the list
  twice, each time with another `ThenInclude`. It is loaded once, and only one of the calls can have its filter.
- **Only `ThenInclude` is about the related entities.** A `Where` or `Take` after an `Include` is for the results.
- **`Include` can stand anywhere before a `Select`**, also after a method of your own that takes and returns an
  `IQueryable<T>`. After a `Select` it throws, also when that selects entities.

### Changes by others

The last save wins, unless the entity counts its changes. This takes a property, which the model does not need to have,
and one line:

```csharp
[OrmEntity]
public sealed partial class UserEntity : User
{
    public List<UserNotificationEntity>? Notifications { get; set; }

    public int Version { get; set; }
}

model.Table<UserEntity>(user => user.HasVersion(u => u.Version));
```

The save writes the number: 1 for a new entity, and one more with every change. Before it changes or removes an entity,
it compares the number of the entity with the stored one. When they differ, nothing is stored, and the `Code` of the
`OrmException` is `Outdated`. The number can go to a client, such as in the `ETag` of a response, and come back with its
changes:

```csharp
UserEntity user = (await db.Users.FindAsync([id]))!;
user.Info = changed.Info;
user.Version = version;    // the one that the client has seen

await db.SaveChangesAsync();
```

- **Only the number of the entity counts**, so nothing has to be loaded.
  `db.Users.Update(new UserEntity { Id = id, Info = changed.Info, Version = version })` does the same, and `Remove`
  compares the number as well.
- **After `Outdated`, read the entity again with a new context.** This one keeps the object that it has.
- **An entity counts its own values and references.** A new notification does not change the version of its user.
- **A program that changes the entity in another way has to raise the number too.** Otherwise nobody notices its change.
- **What is stored already needs a number first**, as for every new property that cannot be `null`. It can be 0.

## Public surface

| Type | Purpose |
| --- | --- |
| `OrmEntityAttribute` | Marks a class that a database stores, or names the model it is written from |
| `IOrmEntity<TSelf>` | What the build writes for every entity: its values and relationships, and how one is created, read and changed |
| `OrmEntityMember` | One of these values: its path, its type, whether it is required, what it is stored as and the conversions |
| `IOrmImplicitModelOperators<T, TEntity>` | The casts between a model and the entity that is written from it, for generic code |
| `OrmModelBuilder` | The base of every database's builder: the shared checks, the neutral model and `Build` |
| `OrmEntityBuilder<TEntity, TRelationship>` | What every database can declare about an entity: `HasKey`, `HasVersion`, `Member`, `HasOne`, `HasMany` |
| `OrmRelationshipBuilder<TEntity, TRelated, TRelationship>` | The other end of a relationship: `WithOne`, `WithMany` |
| `OrmMemberBuilder` | The name that a value is stored under: `HasName` |
| `IOrmModel` | What an application stores and where: `Entities`, `Relationships`, `StoreObjects`. Each database implements it with a model of its own, such as `SqlOrmModel` |
| `IOrmEntity` | Application layer: an entity class with its values, key, version and navigations, and the `StoreObjects` that store it |
| `IOrmEntityMember`, `IOrmEntityNavigation` | Application layer: a member of an entity, which is a stored value or one direction of a relationship |
| `IOrmStoreObject`, `IOrmStoreMember` | Data layer: a table, collection, node, edge or entry, and a column, field or property in it |
| `IOrmContext` | A unit of work: the sets of one database, and one save for all of them |
| `OrmContext` | The base of every database's context, which builds its model once |
| `IOrmEntitySet<T>` | Finds an entity by its key, and notes what to add, update and remove |
| `IOrmQueryableEntitySet<T>` | A set that LINQ can query, for a database with a query language |
| `IOrmNavigationEntitySet<T>` | A set that can also load what its entities relate to: `Include` |
| `IOrmNavigationEntitySet<T, TProperty>` | The same after an `Include`, which can go on from there: `ThenInclude` |
| `OrmQueryableExtensions` | What LINQ does not have: the asynchronous calls, and an `Include` after a `Where` |
| `IOrmQueryProvider` | The provider of a query, which executes it without blocking |
| `OrmException`, `OrmErrorCode` | A save that failed, and the reason in the same words for every database |

## Dependencies

None beyond the BCL at run time. The package carries the source generator
[`Assimalign.Cohesion.SourceGeneration.Orm`](../../../../analyzers/Assimalign.Cohesion.SourceGeneration.Orm/docs/OVERVIEW.md),
so an application that references a database package gets it as well. A project in this repository that declares
entities names it:

```xml
<ItemGroup>
	<CohesionAnalyzerReference Include="Assimalign.Cohesion.SourceGeneration.Orm" />
</ItemGroup>
```

See [DESIGN.md](./DESIGN.md) for the reasons behind the shape, how to add a database, and what is not here
yet.

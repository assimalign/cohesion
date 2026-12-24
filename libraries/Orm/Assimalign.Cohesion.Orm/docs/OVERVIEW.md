# Assimalign.Cohesion.Orm

## Summary

The shared base of the Cohesion ORM. It has three parts:

- **What an entity class is made of.** `[OrmEntity]` marks a class that a database stores, or names a model that
  the build writes the class from. The build also describes it: its values, and which of its properties lead to
  other entities.
- **One neutral model.** `OrmModelBuilder` collects what an application declares, checks it, and describes it
  as an `IOrmModel`: the classes, what they hold and how they relate, without a word about storage. Each
  database derives its own builder and adds its tables, nodes, collections or keys.
- **The contracts to work with the data.** `IOrmContext` saves everything together, `IOrmEntitySet<T>` is a set
  of entities, and `IOrmQuery<T>` is a query. Nothing implements them yet.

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

The build writes the other part of an entity class: which values it stores, and which of its properties
are relationships. A class that cannot be stored is a build error, and so is a model builder that is given a class
without the mark. Nothing reads a class with reflection, so an application can be trimmed or compiled ahead of time.

Stored is every public property that a query can give back, through a setter or through a constructor parameter of its
name. One that has neither is left out, and so is a field. A property with a setter cannot be left out yet, and the
attributes of Entity Framework, such as `[Key]`, `[Column]` and `[NotMapped]`, are not read. An enum, a collection and
every type of .NET is one stored value, and nothing checks yet whether the database can store it.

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

A cast fills in what the model has. `Update` leaves the rest as it is stored, here `CheckedAt`. The build warns about a
property that a cast cannot set, because its value would be lost.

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

`Build` checks the declarations and returns the neutral model. The key of an entity is its `Id` unless `HasKey`
says otherwise, with one selector for each part, as in `line.HasKey(l => l.Order, l => l.Number)`.
`built.ToString()` writes what the database stores, here one line for each table:

```
User (Id, InfoGivenName, InfoSurname) key (Id)
UserNotification (Id, Message, UserId -> User) key (Id)
```

### Several classes in one place

One table, collection, node label or key prefix can hold objects of several classes. Each class then names the value
that tells its objects apart. These two have no base class in common:

```csharp
DocumentModelBuilder model = new();

model.Collection<OrderEntity>("shop", order => order.HasDiscriminator("type", "order"));
model.Collection<CustomerEntity>("shop", customer =>
{
    customer.HasDiscriminator("type", "customer");
    customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
});

IOrmModel built = model.Build();
```

```
shop { checkedAt, id, total, type = order, customerId } key (id)
shop { id, name, type = customer } key (id)
```

The classes share the keys of the place, so an order and a customer in `shop` need different ones. When the class has a
property of this name, such as a `Type`, the property holds the value.

A class that derives from another entity is stored with it when it has no name of its own. It has the key, the names
and the relationships of its base, so a list of notifications can hold e-mails and text messages. The base is abstract
here, and one that is not needs a value as well:

```csharp
model.Table<NotificationEntity>("Notifications");
model.Table<EmailNotificationEntity>(email => email.HasDiscriminator("Kind", "email"));
model.Table<TextNotificationEntity>(text => text.HasDiscriminator("Kind", "text"));
```

## Reading and saving

This is what the contracts are made for. They are here so that the shape can be used and discussed before a
database implements it:

```csharp
// Users and Notifications are sets of the application's own context.
UserEntity? user = await db.Users
    .Where(u => u.Id == id)
    .Include(u => u.Notifications)
    .FirstOrDefaultAsync();

db.Notifications.Add(new UserNotificationEntity { Id = Guid.NewGuid(), Message = "Welcome", User = user });
await db.SaveChangesAsync();
```

C# query syntax works as well, on a query type of our own and not on `IQueryable<T>`:

```csharp
var query = from u in db.Users
            where u.Info!.Surname == surname
            orderby u.Info!.GivenName
            select new UserRow(u.Id, u.Info!.GivenName);

List<UserRow> rows = await query.ToListAsync();
```

A query has `Where`, `OrderBy`, `ThenBy` and their descending forms, `Skip`, `Take`, `Include` and `Select`. It is
sent by `ToListAsync` or `FirstOrDefaultAsync`, or one result at a time by `await foreach` over
`AsAsyncEnumerable()`.

`Add`, `Update` and `Remove` only note a change, and `SaveChangesAsync` stores everything together, or nothing. As in
Entity Framework, `Add` takes along the related entities that are new, and an entity that was loaded needs no
`Update`.

## Public surface

| Type | Purpose |
| --- | --- |
| `OrmEntityAttribute` | Marks a class that a database stores, or names the model it is written from |
| `IOrmEntity<TSelf>` | What the build writes for every entity: its values, and the names of its relationships |
| `OrmEntityMember` | One of these values: its path, its type, what it is stored as and whether it is required |
| `IOrmImplicitModelOperators<T, TEntity>` | The casts between a model and the entity that is written from it, for generic code |
| `OrmModelBuilder` | The base of every database's builder: the shared checks, the neutral model and `Build` |
| `OrmEntityBuilder<TEntity, TRelationship>` | What every database can declare about an entity: `HasKey`, `HasDiscriminator`, `Member`, `HasOne`, `HasMany` |
| `OrmRelationshipBuilder<TEntity, TRelated, TRelationship>` | The other end of a relationship: `WithOne`, `WithMany` |
| `OrmMemberBuilder` | The name that a value is stored under: `HasName` |
| `IOrmModel` | The classes an application stores and how they relate: `Types`, `Entities`, `Relationships` |
| `IOrmType`, `IOrmScalarType`, `IOrmComplexType`, `IOrmEntityType` | A type of the model: a single value, a value object, or an entity |
| `IOrmTypeMember`, `IOrmEntityNavigation` | A value of a type, and one direction of a relationship |
| `IOrmContext` | A unit of work: the sets of one database, and one save for all of them |
| `IOrmEntitySet<T>` | Finds an entity by its key, and notes what to add, update and remove |
| `IOrmQuery<T>` | A query: filter, order, page, include and select |
| `IOrmQuerySet<T>` | A set that can be queried, for a database with a query language |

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

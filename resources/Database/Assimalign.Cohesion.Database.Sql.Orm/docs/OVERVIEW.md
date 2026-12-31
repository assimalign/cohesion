# Assimalign.Cohesion.Database.Sql.Orm

## Summary

Reads and saves the entities of an application in a Cohesion SQL database. The application derives a context
from `SqlOrmContext`. The context declares which table and columns each entity maps to, and which foreign key or join
table holds each relationship.

The model describes a database that exists. The database project declares the schema that creates it, separately, with
`Assimalign.Cohesion.Database.Sql.Schema`. The model does not have to mirror that schema. It maps the tables and columns
that its application uses, under the names they have, and leaves out the rest. It can also give them another shape, such
as a value object over some columns or two classes over one table.

## A context

With the entities from the [overview of the base package](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md):

```csharp
public sealed class UserContext : SqlOrmContext
{
    public UserContext(SqlClient client)
        : base(client)
    {
    }

    public SqlOrmEntitySet<UserEntity> Users => Set<UserEntity>();

    public SqlOrmEntitySet<UserNotificationEntity> Notifications => Set<UserNotificationEntity>();

    protected override void ConfigureModel(SqlModelBuilder model)
    {
        model.Table<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
        model.Table<UserNotificationEntity>();
    }
}
```

An application has one `SqlClient`, which keeps the open connections. It creates a context for each unit of work, such as
a request:

```csharp
await using UserContext db = new(client);
```

There is no factory and no pool of contexts to set up, because a context is only the memory of what it loaded and
noted.

`db.Model.ToString()` writes one line for each table. These are the tables that a schema has by default:

```
User (Id, InfoGivenName, InfoSurname) key (Id)
UserNotification (Id, Message, UserId -> User) key (Id)
```

An arrow marks a foreign key and the table it refers to. A class that also stores the key of the related entity, as
with a `UserId` beside its `User`, needs nothing more: that column is the foreign key. It needs the type of that key.

### Schemas

A table without a schema is in `dbo`, the default one of the database. The context names another one for all of its tables,
or for one table:

```csharp
protected override void ConfigureModel(SqlModelBuilder model)
{
    model.HasDefaultSchema("Hrm");
    model.Table<EmployeeEntity>("Employees");                            // Hrm.Employees
    model.Table<BadgeEntity>("Badges", badge => badge.HasSchema("Access")); // Access.Badges
}
```

A second table from `SplitToTable` is in the schema of its entity, and a join table in the schema that both entities
have. `SplitToTable(...).HasSchema(schema)` and `HasJoinTable(table, schema)` name another one.

### The model

`db.Model` is a `SqlOrmModel`: the tables, and for each entity where it is stored. The queries and saves work with the
same objects. An application can read them too, for example to find the column of a property:

```csharp
SqlOrmModel model = db.Model;

string[] tables = [.. model.Tables.Select(table => table.Name)]; // User, UserNotification

SqlOrmEntity user = model.Entities.Single(entity => entity.Type == typeof(UserEntity));
SqlOrmColumn surname = user.Columns.Single(column => column.Member?.Name == "Info.Surname"); // InfoSurname in User
SqlOrmForeignKey key = user.Navigations.Single().ForeignKey!; // UserId, which refers to Id of User
```

| Class | [Layer](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-neutral-model-and-a-model-of-its-own-for-each-database) | What it adds to the [neutral model](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#the-neutral-model) |
| --- | --- | --- |
| `SqlOrmModel` | Both | `Tables`, with the join tables at the end |
| `SqlOrmEntity` | Application | The `Tables` that store the entity, the first of them as `Table`, and the column of each value in `Columns` |
| `SqlOrmNavigation` | Application | The `ForeignKey` of the relationship, or the `JoinTable` when it is many-to-many |
| `SqlOrmTable` | Data | `Name`, `Schema`, `Columns`, `Key`, `ForeignKeys`, and the `Entities` that are in it |
| `SqlOrmColumn` | Data | `Name`, `Table`, the declared `Type`, and the `Member` of the entity |
| `SqlOrmForeignKey` | Data | The `Column`, and the `TargetColumn` that it refers to |

## Queries

A query is one statement, however many relationships it includes. Values and variables are sent as parameters.

```csharp
List<UserEntity> users = await db.Users
    .Where(u => u.Info!.Surname == surname && u.Notifications!.Any())
    .OrderBy(u => u.Info!.GivenName)
    .Take(20)
    .Include(u => u.Notifications!.OrderByDescending(n => n.Id).Take(5))
    .ToListAsync();
```

These parts of C# work in a `Where`, an `OrderBy` and for the values in a `Select`:

| What | Which |
| --- | --- |
| Comparisons and logic | `==`, `!=`, `<`, `<=`, `>`, `>=`, `Equals`, `CompareTo`, `&&`, <code>&#124;&#124;</code>, `!`, `? :`, `??` |
| Numbers | `+`, `-`, `*`, `/`, `%`, `&` and <code>&#124;</code> (not for a `ulong`), `Math.Abs`, `Floor`, `Ceiling`, `Min`, `Max`, and `Round` with `MidpointRounding.AwayFromZero` |
| Texts | `+`, interpolation, `Length`, `Contains`, `StartsWith`, `EndsWith`, `IndexOf`, `Substring`, `Replace`, `Trim`, `TrimStart`, `TrimEnd`, `ToLower`, `ToUpper`, `IsNullOrEmpty`, `IsNullOrWhiteSpace`, `StringComparison.Ordinal` and `OrdinalIgnoreCase` |
| Dates and times | `Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `Date`, `DayOfWeek`, `DayOfYear` |
| Enums | `==`, `HasFlag`, `&`, and `<` or `>` when the number is stored |
| Bytes | `==` and `SequenceEqual`, which both compare the bytes |
| Conversions | A number to a type that can hold it, an enum to its number, a value object to the type that is stored |
| Values that can be missing | `== null`, `HasValue`, `Value`, `GetValueOrDefault` |
| Lists of the application | `ids.Contains(u.Id)` |
| Lists in a column | `Contains`, `Any()`, `Count` |
| Related entities | Any path, as in `n.User!.Info!.Surname`, `n.User == user`, `n.User == null` |
| Related lists | `Any`, `All`, `Count`, `Sum`, `Min`, `Max`, `Average`, also after `Where` and `Select` |

Everything else throws a `NotSupportedException`: a call of LINQ in the line that makes it, and what a lambda has inside
when the query is sent. Nothing is loaded and filtered in memory without the code saying so. What does not use the
entity is evaluated before the query is sent, as `roles.Contains("admin")` in
`u => roles.Contains("admin") || u.Id == me`.

`Select` can create objects and convert values to any type. The values come from the database, and C# does the rest:

```csharp
List<UserRow> rows = await db.Users
    .Select(u => new UserRow(u.Id, u.Info == null ? "unknown" : u.Info.GivenName + " " + u.Info.Surname, u.Notifications!.Count))
    .ToListAsync();
```

A result has the entity itself only without a `Select`, or when `Select` returns it. Only then does `Include` load
something. [`Include` and `ThenInclude`](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md#related-entities)
are the same for every database.

**What is missing counts as `null`.** `n.User!.Info!.Surname != "Ada"` is true for a notification without a user. C#
would throw there, and Entity Framework does the same as here. A `Select` returns such a value as `null` when its type
allows that, as in `(UserId?)n.User!.Id`. Otherwise the query fails and names the value.

## Saving

```csharp
UserEntity? user = await db.Users.FindAsync([id]);
user!.Info = new UserInfo("Ada", "Lovelace");

db.Notifications.Add(new UserNotificationEntity { Id = Guid.NewGuid(), Message = "Welcome", User = user });
db.Notifications.Remove(old);

int saved = await db.SaveChangesAsync();
```

The save finds what changed in the loaded entities, writes only those columns, and stores everything together or not
at all. The order of the calls does not matter: the save sorts the rows so that the foreign keys allow it.

- **The application gives every new entity its key.** A key that the database generates is not supported yet.
- **A relationship can be changed on either side**, through the reference, the list or the property of the foreign key.
  Afterwards both sides show it.
- **An entity that is taken out of a list loses its reference.** When the reference is part of its key, it is deleted.
  When the reference is required, the save is refused, and `Remove` says that it is meant. It is required when the
  entity also has a property for the foreign key that cannot be `null`, as a `UserId UserId` beside its `User`.
- **Removing an entity does not remove what refers to it.** The `ON DELETE` of the foreign key does that, and without one
  the save fails with `StillReferenced`. The context does not hear about what the database removed.
- **The last save wins, unless the entity has a version.** With
  [`HasVersion`](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md#changes-by-others) a save notices
  that somebody else changed the row in the meantime.

### When a save fails

`SaveChangesAsync` throws an `OrmException`. Its `Code` says what the application can do about it, and its inner
exception has the answer of the database:

| Code | Meaning |
| --- | --- |
| `AlreadyExists` | A new entity has a key, or another unique value, that is taken |
| `NotFound` | The row of a changed or removed entity is gone |
| `Outdated` | The entity has a version, and its row has another one by now |
| `StillReferenced` | Another row refers to a removed entity |
| `ReferenceNotFound` | An entity refers to a row that does not exist |
| `ValueMissing` | A value is required and `null` |
| `Conflict` | Others changed the same rows at every attempt. The save already tried ten times |
| `Unavailable` | The database cannot be reached |
| `OutcomeUnknown` | The connection broke during the last step, so the changes may or may not be stored |
| `Unknown` | The database refused for another reason, such as a `CHECK` |

Except for `OutcomeUnknown`, nothing was stored. The context still knows every change, so the application can correct
the entity and save again. A query that fails throws the `SqlClientException` of the client.

## Coming from Entity Framework

| Entity Framework | Here |
| --- | --- |
| `AddDbContext`, `IDbContextFactory<T>`, `AddPooledDbContextFactory` | One `SqlClient`, and `new UserContext(client)` |
| `DbSet<T>` is an `IQueryable<T>` | So is `SqlOrmEntitySet<T>`. `Max`, `Sum`, `Distinct`, `join` and `group` of a whole query throw, because they are not here yet |
| `ToList()`, `First()`, `Count()` and `foreach` block the thread | They throw. `ToListAsync()`, `FirstOrDefaultAsync()`, `CountAsync()` and `AsAsyncEnumerable()` do not block |
| `CountAsync(condition)`, `AnyAsync(condition)` | `Where(condition)`, and then `CountAsync()` or `AnyAsync()` |
| A query can use a second `DbSet<T>` | It reaches other entities through relationships, as in `u.Notifications!.Any()` |
| The filter of an included list can be repeated | It is given once, and other calls name the list alone |
| Lazy loading, `Load` | `Include`, or a query for the related entities |
| Relationships are found by convention | Each is declared once |
| One query at a time in a context | Queries of one context can run together, but not with a save |
| Keys and default values that the database generates | The application sets them |
| `IsRowVersion`, `IsConcurrencyToken` | `HasVersion`: a number that the save counts. It compares what the property has, so there is no `OriginalValue` to set |
| A removed entity takes along the loaded ones that need it | The database decides, with `ON DELETE` |
| `AsNoTracking` | `Select` into a record. An entity is always tracked |
| `FromSql`, `ExecuteUpdate`, `ExecuteDelete` | A statement of your own through the `SqlClient` |
| `Database.BeginTransaction` | Not here yet. Each save is a transaction of its own |
| Migrations, `EnsureCreated` | The schema ships with the database project |
| `DbUpdateException` | `OrmException` with a `Code` |
| `UseSqlServer(..., o => o.EnableRetryOnFailure())` | A save repeats itself after a conflict |
| Inheritance in one table | [Only in document collections](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#every-class-has-a-place-of-its-own) |

## A model that is not one to one

A value object can use columns of any name, and two classes can map to one table. Here the profile is a
part of the row that a query reads only when it asks for it:

```csharp
public sealed record PersonName(string First, string Last);

[OrmEntity]
public sealed partial class AccountEntity
{
    public Guid Id { get; set; }

    public PersonName Name { get; set; } = new(string.Empty, string.Empty);

    public AccountProfileEntity? Profile { get; set; }
}

[OrmEntity]
public sealed partial class AccountProfileEntity
{
    public Guid Id { get; set; }

    public string? Biography { get; set; }

    public AccountEntity? Account { get; set; }
}
```

```csharp
model.Table<AccountEntity>("Account", account =>
{
    account.Member(a => a.Name.First).HasName("FirstName");
    account.Member(a => a.Name.Last).HasName("LastName");
    account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
});
model.Table<AccountProfileEntity>("Account");
```

```
Account (Id, FirstName, LastName) key (Id)
Account (Id, Biography, Id -> Account) key (Id)
```

Both lines are the same table in the database: `Account (Id, FirstName, LastName, Biography)`. In a one-to-one
relationship `HasForeignKey` names the class that has the column, because it could be either of the two. The call is
what makes the two classes one row: the key of the profile is the key of its account.

### One class over two tables

The other way around works as well. `SplitToTable` names a second table of an entity and what is in it, here
everything that `Info` holds:

```csharp
model.Table<UserEntity>(user =>
{
    user.HasMany(u => u.Notifications).WithOne(n => n.User);
    user.SplitToTable("UserInfo", u => u.Info);
});
model.Table<UserNotificationEntity>();
```

```
User (Id) key (Id)
UserInfo (UserId, GivenName, Surname) key (UserId)
UserNotification (Id, Message, UserId -> User) key (Id)
```

Both tables have the key of the user. In the second one its column is named `UserId`, as a foreign key to the
user is. Entity Framework gives it the name that it has in the first table, and
`user.SplitToTable(...).HasKey("Id")` does the same.

Split a class when the application always works with the whole object. When it reads the second part only on
request, make that part a class of its own with a one-to-one relationship, as the account does above.

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.Sql.Client`, which runs the statements and keeps the connections.

See [DESIGN.md](./DESIGN.md) for the conventions, how queries and saves work, what the builder refuses, and what is not
here yet.

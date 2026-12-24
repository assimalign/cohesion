# Assimalign.Cohesion.Database.Sql.Orm

## Summary

Maps entity classes to the tables of a Cohesion SQL database. `SqlModelBuilder` declares which table and
columns each entity maps to, and which foreign key or join table holds each relationship.

The model describes a database that exists. The schema that creates it is declared separately, with
`SqlSchemaBuilder` from `Assimalign.Cohesion.Database.Sql.Schema`, and ships with the database project.

## Usage

With the entities from the [overview of the base package](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md):

```csharp
SqlModelBuilder model = new();

model.Table<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
model.Table<UserNotificationEntity>();

IOrmModel built = model.Build();
```

`built.ToString()` writes one line for each table. These are the tables that a schema has by default:

```
User (Id, InfoGivenName, InfoSurname) key (Id)
UserNotification (Id, Message, UserId -> User) key (Id)
```

An arrow marks a foreign key and the table it refers to. A class that also stores the key of the related entity, as
with a `UserId` beside its `User`, needs nothing more: that column is the foreign key. It needs the type of that key.

### A model that is not one to one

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

### Rows of several classes

A table can also have rows of different kinds. The classes derive from one entity here, so only that one has a name, and
the others say which value their rows have:

```csharp
[OrmEntity]
public abstract partial class NotificationEntity
{
    public Guid Id { get; set; }

    public string? Message { get; set; }
}

[OrmEntity]
public sealed partial class EmailNotificationEntity : NotificationEntity
{
    public string? Address { get; set; }
}

[OrmEntity]
public sealed partial class TextNotificationEntity : NotificationEntity
{
    public string? Phone { get; set; }
}
```

```csharp
model.Table<NotificationEntity>("Notifications");
model.Table<EmailNotificationEntity>(email => email.HasDiscriminator("Kind", "email"));
model.Table<TextNotificationEntity>(text => text.HasDiscriminator("Kind", "text"));
```

```
Notifications (Id, Message, Kind) key (Id)
Notifications (Id, Message, Address, Kind = email) key (Id)
Notifications (Id, Message, Phone, Kind = text) key (Id)
```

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
- `Assimalign.Cohesion.Database.Sql.Client`, which will run the queries. Nothing calls it yet.

See [DESIGN.md](./DESIGN.md) for the conventions and what the builder refuses.

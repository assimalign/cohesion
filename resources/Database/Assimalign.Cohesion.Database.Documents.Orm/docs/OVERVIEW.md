# Assimalign.Cohesion.Database.Documents.Orm

## Summary

Reads and saves the entities of an application in a Cohesion Documents database. The application derives a context
from `DocumentOrmContext`. The context declares which collection each entity maps to. A value object is an object inside
the document, and a relationship is a field with the id of the related document.

The model describes a database that exists. A context creates neither a collection nor an index.

## A context

With the entities from the [overview of the base
package](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/OVERVIEW.md):

```csharp
public sealed class UserContext : DocumentOrmContext
{
    public UserContext(DocumentClient client)
        : base(client)
    {
    }

    public DocumentOrmEntitySet<UserEntity> Users => Set<UserEntity>();

    public DocumentOrmEntitySet<UserNotificationEntity> Notifications => Set<UserNotificationEntity>();

    protected override void ConfigureModel(DocumentModelBuilder model)
    {
        model.Collection<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
        model.Collection<UserNotificationEntity>();
    }
}
```

An application has one `DocumentClient`, which keeps the open connections. It creates a context for each unit of work,
such as a request:

```csharp
await using UserContext db = new(client);
```

`db.Model.ToString()` writes one line for each collection, with the path of every field:

```
users { id, info.givenName, info.surname } key (id)
userNotifications { id, message, userId } key (id)
```

A user and a notification are stored like this:

```json
{ "id": "3f0c5a52-2f0c-4b39-8f4a-6d1f2f5f9a01", "info": { "givenName": "Ada", "surname": "Lovelace" } }
```

```json
{ "id": "71b2e0a4-9a3e-4f57-b0c1-0e6a1c7d4b02", "message": "Welcome", "userId": "3f0c5a52-2f0c-4b39-8f4a-6d1f2f5f9a01" }
```

The id of a document is the key of its entity. The key is a field as well, so that other programs and statements of
your own can use it.

**Every field with a reference needs an index.** Without one, loading the notifications of one user reads
[those of all users](./DESIGN.md#what-it-costs):

```sql
CREATE INDEX byUser ON userNotifications (userId)
```

A page of the users by their surnames needs one for the order. `INCLUDE MISSING` puts the users without a surname into
it, and without them the database does not use it:

```sql
CREATE INDEX bySurname ON users (info.surname INCLUDE MISSING)
```

### The model

`db.Model` is a `DocumentOrmModel`: the collections, and for each entity the fields of its documents. The queries and
saves work with the same objects. An application can read them too, for example to find the field of a property:

```csharp
DocumentOrmEntity user = db.Model.Entities.Single(entity => entity.Type == typeof(UserEntity));

string collection = user.Collection.Name; // users
DocumentOrmField surname = user.Fields.Single(field => field.Member?.Name == "Info.Surname"); // info.surname
DocumentOrmField reference = user.Navigations.Single().Field; // userId of a notification
```

| Class | [Layer](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#one-neutral-model-and-a-model-of-its-own-for-each-database) | What it adds to the [neutral model](../../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#the-neutral-model) |
| --- | --- | --- |
| `DocumentOrmModel` | Both | `Collections` |
| `DocumentOrmEntity` | Application | The `Collection`, the `Fields`, and the `Discriminator` with its `DiscriminatorValue` when [several classes share the collection](#several-classes-in-one-collection) |
| `DocumentOrmNavigation` | Application | The `Field` with the key of the related document, or with an array of keys |
| `DocumentOrmCollection` | Data | `Name`, `Fields`, and the `Entities` that are in it |
| `DocumentOrmField` | Data | `Name`, which is the path in the document, and the `Member` of the entity |

### How values are stored

| In C# | In the document |
| --- | --- |
| `string`, `char`, `Guid` | A text |
| `bool` | `true` or `false` |
| Whole numbers, `decimal`, `double`, `float` | A number |
| An enum | Its number |
| `DateTime`, `DateTimeOffset` | A text in UTC, such as `2026-03-04T05:06:07.0000000Z` |
| `DateOnly`, `TimeOnly` | A text, such as `2026-03-04` |
| `TimeSpan` | The number of its ticks |
| `byte[]` | A Base64 text |
| A list or an array of these | An array |
| A value object | An object, or a single value when it has one property |
| A reference | The id of the related document, which is always a text |
| A many-to-many list | An array of ids |
| `null` | No field |

A number in the database is a decimal with up to 28 decimal places. A `double` that does not fit without rounding, such
as `1E-30`, is refused before anything is sent.

## Several classes in one collection

One collection can hold documents of several classes. Each class then names the value that tells its documents apart.
These two have no base class in common:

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

The classes share the keys of the collection, so an order and a customer in `shop` need different ones. When the class
has a property of this name, such as a `Type`, the property holds the value.

A class that derives from another entity is stored with it when it has no name of its own. It has the key, the names
and the relationships of its base, so a list of notifications can hold e-mails and text messages. The base is abstract
here, and one that is not needs a value as well:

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
model.Collection<NotificationEntity>("notifications");
model.Collection<EmailNotificationEntity>(email => email.HasDiscriminator("kind", "email"));
model.Collection<TextNotificationEntity>(text => text.HasDiscriminator("kind", "text"));
```

```
notifications { id, message } key (id)
notifications { id, message, address, kind = email } key (id)
notifications { id, message, phone, kind = text } key (id)
```

A query for `NotificationEntity` returns each document as the class that its `kind` names. The set of a derived class,
`Set<EmailNotificationEntity>()`, has only its own documents. A condition cannot ask for the class with `is`.

The context sees only documents with a value that the model knows. It neither returns nor changes any other.

## Queries

A query is one request, however many relationships it includes. Values and variables are sent as parameters.

```csharp
List<UserEntity> users = await db.Users
    .Where(u => u.Info!.Surname == surname && u.Notifications!.Any())
    .OrderBy(u => u.Info!.GivenName)
    .Take(20)
    .Include(u => u.Notifications!.OrderByDescending(n => n.Id).Take(5))
    .ToListAsync();
```

`Where`, `OrderBy` and `Select` can use [the same parts of C# as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#queries). OQL, the language of this database, cannot
evaluate a few of them, and a query that has one throws a `NotSupportedException`:

- `HasFlag` and `&` on an enum, `TrimStart` and `TrimEnd`.
- A number, a date or a `Guid` as a part of a text, as in `o.Series + o.Number == code`. A `Select` can do it, because
  C# puts the text together there.
- The entity of the query in a condition on a list that is reached through another entity, as in
  `o.Customer!.Orders!.Any(other => other.Total > o.Total)`.
- An order by a property that holds a reference to a number, as in `OrderBy(o => o.CustomerId)`. With
  `o.Customer!.Id` it works.

**What is missing counts as `null`**, also a related document that is gone. Nothing in the database prevents somebody
from removing a user who has notifications, and `n.User == null` is true for these notifications afterwards.

**A document without a required value is an error.** The query names the field instead of making up a value. When a
class gets a new property, make it nullable, or give the stored documents a value first:

```sql
UPDATE users AS t SET t.level = 0 WHERE t.level IS MISSING
```

## Saving

```csharp
UserEntity? user = await db.Users.FindAsync([id]);
user!.Info = new UserInfo("Ada", "Lovelace");

db.Notifications.Add(new UserNotificationEntity { Id = Guid.NewGuid(), Message = "Welcome", User = user });
db.Notifications.Remove(old);

int saved = await db.SaveChangesAsync();
```

[Everything about saving in SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#saving) that does not need
a foreign key holds here as well. The save finds what changed in the loaded entities, writes only those fields, and
stores everything together or not at all, also in several collections. This is different:

- **Nothing checks a reference.** An entity can refer to a document that does not exist, and new entities can refer to
  each other in a circle, such as a team and its first member.
- **Removing an entity leaves the references to it.** They count as `null` from then on. Remove what depends on the
  entity in the same save.
- **Fields that the class does not have stay in the document.** Two applications can keep different things about a user
  in one collection.

A save that fails throws an `OrmException` with [the same codes as in
SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#when-a-save-fails). `StillReferenced` and
`ReferenceNotFound` do not occur here. A query that fails throws the `DocumentClientException` of the client.

## Coming from Entity Framework

The [table for SQL](../../Assimalign.Cohesion.Database.Sql.Orm/docs/OVERVIEW.md#coming-from-entity-framework) holds for
documents as well, except that several classes can share a collection. Two things go further than the provider of Entity
Framework for Azure Cosmos DB:

- `Include` loads entities from other documents and other collections.
- A save is one transaction, whichever collections it changes. There are no partitions to think of.

## Dependencies

- `Assimalign.Cohesion.Orm`, the base.
- `Assimalign.Cohesion.Database.Documents.Client`, which runs the statements and keeps the connections.

See [DESIGN.md](./DESIGN.md) for the conventions, how queries and saves work, when to nest instead of refer, and what is
not here yet.
